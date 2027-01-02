// The editor's document, as ProseMirror's JSON, and what can be done to it. Nothing here
// touches a page, so it runs in Node too, where its tests are (client/rich-text-tests).
//
// A place in the text is { block, offset }: one of the document's own text blocks, and how
// many characters into it, a line break counting as one. A selection is { anchor, head }.
// The functions change the document they are given and answer with the selection to show
// afterwards, or null where they had nothing to do.

const MARK_ORDER = ["link", "bold", "italic", "underline", "strike", "code", "subscript", "superscript", "textStyle", "highlight", "comment"];
const TEXT_BLOCKS = new Set(["paragraph", "heading", "codeBlock"]);
const LISTS = new Set(["bulletList", "orderedList", "taskList"]);
const ITEMS = new Set(["listItem", "taskItem"]);
const CELLS = new Set(["tableCell", "tableHeader"]);
const VOIDS = new Set(["horizontalRule", "image"]);
const DEEPEST_LIST = 8;

export const isTextBlock = node => TEXT_BLOCKS.has(node.type);
export const isList = node => LISTS.has(node.type);
export const isItem = node => ITEMS.has(node.type);
export const isCell = node => CELLS.has(node.type);

// A block that holds no text: a rule, or an image.
export const isVoid = node => VOIDS.has(node.type);

export const paragraph = (content = []) => ({ type: "paragraph", content: [...content] });
export const heading = (level, content = []) => ({ type: "heading", attrs: { level }, content: [...content] });
export const emptyDocument = () => ({ type: "doc", content: [paragraph()] });
const textNode = (text, marks = []) => marks.length ? { type: "text", marks: sorted(marks), text } : { type: "text", text };
const makeItem = (listType, content, checked = false) =>
    listType === "taskList" ? { type: "taskItem", attrs: { checked }, content } : { type: "listItem", content };
const makeList = (type, content) =>
    type === "orderedList" ? { type, attrs: { start: 1, type: null }, content } : { type, content };
const makeCell = (header = false) =>
    ({ type: header ? "tableHeader" : "tableCell", attrs: { colspan: 1, rowspan: 1, colwidth: null }, content: [paragraph()] });

const sorted = marks => [...marks].sort((a, b) => MARK_ORDER.indexOf(a.type) - MARK_ORDER.indexOf(b.type));
const sameMarks = (a, b) => JSON.stringify(a.marks ?? []) === JSON.stringify(b.marks ?? []);
const marksOf = node => node.marks ?? [];
const sizeOf = node => node.type === "text" ? node.text.length : 1;

// Takes in a body from the server, leaving the caller's own copy alone, with a list of
// content on every node that can have one.
export function read(body) {
    const doc = structuredClone(body ?? emptyDocument());
    fill(doc);
    return normalise(doc);
}

function fill(node) {
    if (node.type === "text" || node.type === "hardBreak" || isVoid(node)) {
        return;
    }
    node.content ??= [];
    node.content.forEach(fill);
}

// The document as it is kept: no node carries an empty list of content.
export function write(doc) {
    const { content, ...rest } = doc;
    return content?.length ? { ...rest, content: content.map(write) } : rest;
}

// Every text block, rule and image in the order they are read, and what each node sits in.
export function survey(doc) {
    const leaves = [];
    const parents = new Map();
    const visit = node => {
        if (isTextBlock(node) || isVoid(node)) {
            leaves.push(node);
            return;
        }
        for (const child of node.content) {
            parents.set(child, node);
            visit(child);
        }
    };
    visit(doc);
    const blocks = leaves.filter(isTextBlock);
    return { leaves, blocks, parents };
}

function ancestors(parents, node) {
    const line = [];
    for (let at = parents.get(node); at; at = parents.get(at)) {
        line.push(at);
    }
    return line;
}

const closest = (parents, node, test) => ancestors(parents, node).find(test);

export const sizeOfBlock = block => block.content.reduce((sum, node) => sum + sizeOf(node), 0);
export const textOf = block => block.content.map(node => node.type === "text" ? node.text : "\n").join("");
export const caret = (block, offset = 0) => ({ anchor: { block, offset }, head: { block, offset } });
export const isCollapsed = sel => sel.anchor.block === sel.head.block && sel.anchor.offset === sel.head.offset;

export function ordered(doc, sel) {
    const { blocks } = survey(doc);
    const a = blocks.indexOf(sel.anchor.block);
    const h = blocks.indexOf(sel.head.block);
    const forward = a < h || (a === h && sel.anchor.offset <= sel.head.offset);
    return forward ? { from: sel.anchor, to: sel.head } : { from: sel.head, to: sel.anchor };
}

export function blocksIn(doc, sel) {
    const { blocks } = survey(doc);
    const { from, to } = ordered(doc, sel);
    const covered = blocks.slice(blocks.indexOf(from.block), blocks.indexOf(to.block) + 1);

    // Reaching only the very start of the last block is not having chosen it.
    return covered.length > 1 && to.offset === 0 ? covered.slice(0, -1) : covered;
}

function piece(content, from, to) {
    const taken = [];
    let at = 0;
    for (const node of content) {
        const size = sizeOf(node);
        const start = Math.max(from - at, 0);
        const end = Math.min(to - at, size);
        if (start < end) {
            taken.push(node.type === "text" ? { ...node, text: node.text.slice(start, end) } : { ...node });
        }
        at += size;
    }
    return taken;
}

function joined(content) {
    const result = [];
    for (const node of content) {
        const last = result.at(-1);
        if (node.type === "text" && !node.text) {
            continue;
        }
        if (last?.type === "text" && node.type === "text" && sameMarks(last, node)) {
            last.text += node.text;
        } else {
            result.push({ ...node });
        }
    }
    return result;
}

function replace(block, from, to, content) {
    const size = sizeOfBlock(block);
    block.content = joined([...piece(block.content, 0, from), ...content, ...piece(block.content, to, size)]);
}

// Text to go into a block, where a line of code ends in a character rather than a break.
function fitted(block, content) {
    if (block.type !== "codeBlock") {
        return content.flatMap(node => node.type === "text" && node.text.includes("\n") ? brokenAtLines(node) : [node]);
    }
    return content.map(node => textNode(node.type === "text" ? node.text : "\n"));
}

const brokenAtLines = node => node.text.split("\n").flatMap((line, i) => [
    ...(i ? [{ type: "hardBreak" }] : []),
    ...(line ? [{ ...node, text: line }] : []),
]);

// Takes a node out, and what held it where nothing else is left in it.
function remove(doc, node) {
    const { parents } = survey(doc);
    for (let at = node; at && at !== doc; ) {
        const parent = parents.get(at);
        parent.content.splice(parent.content.indexOf(at), 1);
        if (parent.content.length || parent === doc) {
            break;
        }
        if (isCell(parent)) {
            parent.content.push(paragraph());
            break;
        }
        at = parent;
    }
    if (!doc.content.length) {
        doc.content.push(paragraph());
    }
}

// Puts right what taking things out can leave behind: an item that starts with the list
// nested in it gives way to that list's items, and any other item starts with a paragraph.
function normalise(doc) {
    const visit = node => {
        if (!node.content || isTextBlock(node)) {
            if (isTextBlock(node)) {
                node.content = joined(node.content);
            }
            return;
        }
        if (isList(node)) {
            for (let i = 0; i < node.content.length; i++) {
                const item = node.content[i];
                const first = item.content[0];
                if (first && isList(first)) {
                    const [inner, ...rest] = item.content;
                    const items = inner.content.map(child => asItem(child, node.type));
                    items.at(-1).content.push(...rest);
                    node.content.splice(i, 1, ...items);
                    i--;
                } else if (first?.type !== "paragraph") {
                    item.content.unshift(paragraph());
                }
            }
        }
        node.content.forEach(visit);
        if ((node.type === "doc" || isCell(node) || node.type === "blockquote") && !node.content.length) {
            node.content.push(paragraph());
        }
    };
    visit(doc);
    return doc;
}

const asItem = (item, listType) =>
    (listType === "taskList") === (item.type === "taskItem") ? item : makeItem(listType, item.content);

export function removeRange(doc, sel) {
    if (isCollapsed(sel)) {
        return sel;
    }
    const { from, to } = ordered(doc, sel);
    if (from.block === to.block) {
        replace(from.block, from.offset, to.offset, []);
        return caret(from.block, from.offset);
    }

    const { leaves, parents } = survey(doc);
    const first = leaves.indexOf(from.block);
    const last = leaves.indexOf(to.block);
    const cellOf = node => closest(parents, node, isCell);
    const merges = cellOf(from.block) === cellOf(to.block);
    const tail = piece(to.block.content, to.offset, sizeOfBlock(to.block));

    // A table goes only where all of it was chosen; otherwise its cells are emptied.
    const wholeTable = node => ancestors(parents, node).filter(a => a.type === "table").findLast(table => {
        const own = leaves.filter(leaf => ancestors(parents, leaf).includes(table));
        return leaves.indexOf(own[0]) > first && leaves.indexOf(own.at(-1)) < last;
    });

    replace(from.block, from.offset, sizeOfBlock(from.block), merges ? fitted(from.block, tail) : []);
    const gone = new Set();
    for (const leaf of leaves.slice(first + 1, last + 1)) {
        const table = wholeTable(leaf);
        if (table) {
            gone.add(table);
        } else if (leaf === to.block && !merges) {
            leaf.content = tail;
        } else if (cellOf(leaf) && cellOf(leaf) !== cellOf(from.block)) {
            if (isTextBlock(leaf)) {
                leaf.content = [];
            }
        } else {
            gone.add(leaf);
        }
    }
    gone.forEach(node => remove(doc, node));
    normalise(doc);
    return caret(from.block, from.offset);
}

export function insertText(doc, sel, text, marks = []) {
    const at = removeRange(doc, sel).head;
    const content = fitted(at.block, [textNode(text, at.block.type === "codeBlock" ? [] : marks)]);
    replace(at.block, at.offset, at.offset, content);
    return caret(at.block, at.offset + text.length);
}

export function insertBreak(doc, sel) {
    const at = removeRange(doc, sel).head;
    replace(at.block, at.offset, at.offset, [at.block.type === "codeBlock" ? textNode("\n") : { type: "hardBreak" }]);
    return caret(at.block, at.offset + 1);
}

// Marks

export function marksAt(block, offset) {
    let at = 0;
    for (const node of block.content) {
        const end = at + sizeOf(node);
        if (offset > at && offset <= end || offset === 0 && at === 0) {
            return marksOf(node);
        }
        at = end;
    }
    return [];
}

// What text typed at a place takes on: what is before it, but a link or a passage someone
// commented on ends where it ends.
export function marksForTyping(block, offset) {
    const after = marksAt(block, offset + 1);
    return marksAt(block, offset).filter(mark =>
        mark.type !== "link" && mark.type !== "comment"
        || offset > 0 && offset < sizeOfBlock(block) && after.some(m => JSON.stringify(m) === JSON.stringify(mark)));
}

// Each block the selection reaches, with the part of it that is covered.
function* parts(doc, sel) {
    const { from, to } = ordered(doc, sel);
    for (const block of blocksIn(doc, sel)) {
        const start = block === from.block ? from.offset : 0;
        const end = block === to.block ? to.offset : sizeOfBlock(block);
        if (start < end) {
            yield { block, start, end };
        }
    }
}

const textIn = (doc, sel) =>
    [...parts(doc, sel)].flatMap(({ block, start, end }) => piece(block.content, start, end).filter(n => n.type === "text"));

export function activeMarks(doc, sel) {
    if (isCollapsed(sel)) {
        return marksAt(sel.head.block, sel.head.offset);
    }
    const texts = textIn(doc, sel);
    return texts.length ? marksOf(texts[0]).filter(mark => texts.every(t => marksOf(t).some(m => JSON.stringify(m) === JSON.stringify(mark)))) : [];
}

function changeMarks(doc, sel, change) {
    for (const { block, start, end } of parts(doc, sel)) {
        if (block.type === "codeBlock") {
            continue;
        }
        const content = piece(block.content, start, end).map(node => {
            if (node.type !== "text") {
                return node;
            }
            const { marks, ...rest } = node;
            const changed = sorted(change(marks ?? []));
            return changed.length ? { ...rest, marks: changed } : rest;
        });
        replace(block, start, end, content);
    }
    return sel;
}

// Code stands alone, as does a raised or a lowered letter.
export function withMark(marks, type, attrs) {
    if (type !== "code" && type !== "comment" && marks.some(m => m.type === "code")) {
        return marks;
    }
    const against = { subscript: ["superscript"], superscript: ["subscript"] }[type] ?? [];
    const kept = type === "code" ? marks.filter(m => m.type === "comment") : marks.filter(m => m.type !== type && !against.includes(m.type));
    return sorted([...kept, attrs ? { type, attrs } : { type }]);
}

export function toggleMark(doc, sel, type) {
    const texts = textIn(doc, sel);
    const on = texts.length > 0 && texts.every(t => marksOf(t).some(m => m.type === type));
    return changeMarks(doc, sel, marks => on ? marks.filter(m => m.type !== type) : withMark(marks, type));
}

export const setMark = (doc, sel, type, attrs) => changeMarks(doc, sel, marks => withMark(marks, type, attrs));
export const clearMark = (doc, sel, type) => changeMarks(doc, sel, marks => marks.filter(m => m.type !== type));

export const clearFormatting = (doc, sel) => changeMarks(doc, sel, marks => marks.filter(m => m.type === "comment" || m.type === "link"));

// The whole of the link a place is in.
export function linkAround(sel) {
    const { block, offset } = sel.head;
    const link = marksAt(block, offset).find(m => m.type === "link") ?? marksAt(block, offset + 1).find(m => m.type === "link");
    if (!link) {
        return null;
    }
    const has = node => marksOf(node).some(m => m.type === "link" && m.attrs.href === link.attrs.href);
    let at = 0;
    let start = null;
    for (const node of block.content) {
        const end = at + sizeOf(node);
        if (has(node)) {
            start ??= at;
            if (offset >= start && offset <= end && !has(block.content[block.content.indexOf(node) + 1] ?? {})) {
                return { href: link.attrs.href, sel: { anchor: { block, offset: start }, head: { block, offset: end } } };
            }
        } else {
            start = null;
        }
        at = end;
    }
    return null;
}

export const linkAttributes = href => ({ href, target: "_blank", rel: "noopener noreferrer nofollow", class: null });

// An address as someone types one, or null for one that may not be linked to.
export function readAddress(typed) {
    const text = typed.trim();
    if (!text || /\s/.test(text) || text.length > 2000) {
        return null;
    }
    const full = /^[a-z][a-z0-9+.-]*:(?!\d+(\/|$))/i.test(text) ? text : /^[^@/]+@[^@/]+\.[^@/]+$/.test(text) ? `mailto:${text}` : `https://${text}`;
    try {
        const { protocol, hostname } = new URL(full);
        if (protocol === "mailto:") {
            return /[?#]/.test(full) ? null : full;
        }
        return (protocol === "http:" || protocol === "https:") && hostname ? full : null;
    } catch {
        return null;
    }
}

// Blocks

export function blockType(doc, sel) {
    const kinds = new Set(blocksIn(doc, sel).map(b => b.type === "heading" ? `heading${b.attrs.level}` : b.type));
    return kinds.size === 1 ? [...kinds][0] : null;
}

export function around(doc, sel, test) {
    const { parents } = survey(doc);
    return blocksIn(doc, sel).every(block => closest(parents, block, test));
}

export function listType(doc, sel) {
    const { parents } = survey(doc);
    const kinds = new Set(blocksIn(doc, sel).map(b => closest(parents, b, isList)?.type ?? null));
    return kinds.size === 1 ? [...kinds][0] : null;
}

// Turns blocks into paragraphs, headings or code; asked for what they already are, into
// paragraphs.
export function setBlock(doc, sel, type, attrs) {
    const name = type === "heading" ? `heading${attrs.level}` : type;
    const to = blockType(doc, sel) === name ? "paragraph" : type;
    const covered = blocksIn(doc, sel);
    const ends = { anchor: { ...sel.anchor }, head: { ...sel.head } };

    if (to !== "paragraph") {
        for (const block of covered) {
            for (let guard = 0; guard < 64; guard++) {
                const { parents } = survey(doc);
                const item = parents.get(block);
                if (!isItem(item) || item.content[0] !== block) {
                    break;
                }
                lift(doc, item);
            }
        }
    }

    for (const block of covered) {
        const wasCode = block.type === "codeBlock";
        block.type = to;
        if (to === "heading") {
            block.attrs = { level: attrs.level };
        } else if (to === "codeBlock") {
            block.attrs = { language: null };
        } else {
            delete block.attrs;
        }
        if (to === "codeBlock" || wasCode) {
            block.content = joined(fitted(block, block.content));
        }
    }

    if (to === "codeBlock") {
        joinCode(doc, covered, ends);
    }
    normalise(doc);
    return ends;
}

// Lines chosen together and made code are one piece of code.
function joinCode(doc, covered, ends) {
    const { parents } = survey(doc);
    const [first, ...rest] = covered;
    let last = first;
    let into = first;
    for (const block of rest) {
        const parent = parents.get(block);
        if (parent !== parents.get(into) || parent.content.indexOf(block) !== parent.content.indexOf(last) + 1) {
            into = last = block;
            continue;
        }
        const before = sizeOfBlock(into) + 1;
        into.content = joined([...into.content, textNode("\n"), ...block.content]);
        parent.content.splice(parent.content.indexOf(block), 1);
        for (const end of [ends.anchor, ends.head]) {
            if (end.block === block) {
                end.block = into;
                end.offset += before;
            }
        }
    }
}

// The run of neighbours, all in one place that can hold any block, that covers a selection.
function neighbours(doc, sel) {
    const { parents } = survey(doc);
    const { from } = ordered(doc, sel);
    const lastBlock = blocksIn(doc, sel).at(-1);
    const lineOf = block => [block, ...ancestors(parents, block)];
    const a = lineOf(from.block);
    const b = lineOf(lastBlock);
    let i = a.findIndex(node => b.includes(node) && node !== from.block);
    let holder = a[i];
    const holds = node => node.type === "doc" || node.type === "blockquote" || isCell(node) || isItem(node) && a[i - 1] !== node.content[0];
    while (!holds(holder)) {
        holder = a[++i];
    }
    const start = holder.content.indexOf(a[i - 1]);
    const end = holder.content.indexOf(b[b.indexOf(holder) - 1]);
    return { holder, start, end };
}

export function toggleQuote(doc, sel) {
    const { parents } = survey(doc);
    const quotes = new Set(blocksIn(doc, sel).map(b => closest(parents, b, n => n.type === "blockquote")));
    if (!quotes.has(undefined)) {
        for (const quote of quotes) {
            const parent = survey(doc).parents.get(quote);
            parent.content.splice(parent.content.indexOf(quote), 1, ...quote.content);
        }
        return sel;
    }
    const { holder, start, end } = neighbours(doc, sel);
    const inside = holder.content.slice(start, end + 1);
    holder.content.splice(start, inside.length, { type: "blockquote", content: inside });
    return sel;
}

// Lists

export function toggleList(doc, sel, type) {
    const covered = blocksIn(doc, sel);
    const { parents } = survey(doc);
    const lists = covered.map(b => closest(parents, b, isList));

    if (lists.every(list => list?.type === type)) {
        return outdent(doc, sel);
    }

    for (const list of new Set(lists.filter(l => l && l.type !== type))) {
        list.type = type;
        if (type === "orderedList") {
            list.attrs = { start: 1, type: null };
        } else {
            delete list.attrs;
        }
        list.content = list.content.map(item => asItem(item, type));
    }

    for (const block of covered.filter((_, i) => !lists[i])) {
        const { parents: now } = survey(doc);
        const parent = now.get(block);
        const at = parent.content.indexOf(block);
        if (block.type !== "paragraph") {
            block.content = block.type === "codeBlock" ? fitted(paragraph(), block.content) : block.content;
            block.type = "paragraph";
            delete block.attrs;
        }
        const item = makeItem(type, [block]);
        const before = parent.content[at - 1];
        const after = parent.content[at + 1];
        if (before?.type === type) {
            before.content.push(item);
            parent.content.splice(at, 1);
            if (after?.type === type) {
                before.content.push(...after.content);
                parent.content.splice(at, 1);
            }
        } else if (after?.type === type) {
            after.content.unshift(item);
            parent.content.splice(at, 1);
        } else {
            parent.content[at] = makeList(type, [item]);
        }
    }
    normalise(doc);
    return sel;
}

// The items a selection covers, leaving out those nested in another that is covered.
function coveredItems(doc, sel) {
    const { parents } = survey(doc);
    const items = [...new Set(blocksIn(doc, sel).map(b => closest(parents, b, isItem)).filter(Boolean))];
    return items.filter(item => !ancestors(parents, item).some(a => items.includes(a)));
}

// Brings an item out of its list by one level.
function lift(doc, item) {
    const { parents } = survey(doc);
    const list = parents.get(item);
    const holder = parents.get(list);
    const at = list.content.indexOf(item);
    const after = list.content.slice(at + 1);

    if (isItem(holder)) {
        const outer = parents.get(holder);
        list.content.length = at;
        if (after.length) {
            const last = item.content.at(-1);
            if (last.type === list.type) {
                last.content.push(...after);
            } else {
                item.content.push({ ...list, content: after });
            }
        }
        const place = holder.content.indexOf(list);
        if (!at) {
            holder.content.splice(place, 1);
        }
        const moved = asItem(item, outer.type);
        moved.content.push(...holder.content.splice(at ? place + 1 : place));
        outer.content.splice(outer.content.indexOf(holder) + 1, 0, moved);
        return;
    }

    const place = holder.content.indexOf(list);
    const pieces = [
        ...(at ? [{ ...list, content: list.content.slice(0, at) }] : []),
        ...item.content,
        ...(after.length ? [{ ...list, content: after }] : []),
    ];
    holder.content.splice(place, 1, ...pieces);
}

export function outdent(doc, sel) {
    const items = coveredItems(doc, sel);
    if (!items.length) {
        return null;
    }
    items.forEach(item => lift(doc, item));
    normalise(doc);
    return sel;
}

export function indent(doc, sel) {
    const items = coveredItems(doc, sel);
    let moved = false;
    for (const item of items) {
        const { parents } = survey(doc);
        const list = parents.get(item);
        const at = list.content.indexOf(item);
        if (!at || ancestors(parents, item).filter(isList).length >= DEEPEST_LIST) {
            continue;
        }
        const before = list.content[at - 1];
        const nested = before.content.at(-1);
        list.content.splice(at, 1);
        if (nested.type === list.type) {
            nested.content.push(item);
        } else {
            before.content.push(makeList(list.type, [item]));
        }
        moved = true;
    }
    return moved ? sel : null;
}

export function toggleTask(doc, block) {
    const item = closest(survey(doc).parents, block, isItem);
    if (item?.type !== "taskItem") {
        return false;
    }
    item.attrs = { checked: !item.attrs?.checked };
    return true;
}

// Return and the delete keys

export function splitBlock(doc, sel) {
    const { block, offset } = removeRange(doc, sel).head;
    const size = sizeOfBlock(block);

    if (block.type === "codeBlock") {
        const text = textOf(block);
        if (offset < size || !text.endsWith("\n")) {
            return insertBreak(doc, caret(block, offset));
        }
        // A second return at the end of the code leaves it.
        replace(block, size - 1, size, []);
        return placeAfter(doc, block, paragraph());
    }

    const { parents } = survey(doc);
    const parent = parents.get(block);
    const at = parent.content.indexOf(block);

    if (isItem(parent)) {
        if (!size && parent.content.length === 1) {
            return outdent(doc, caret(block));
        }
        if (at === 0 || !size) {
            const list = parents.get(parent);
            const right = at === 0 ? paragraph(piece(block.content, offset, size)) : block;
            const rest = parent.content.splice(at + 1);
            if (at === 0) {
                replace(block, offset, size, []);
            } else {
                parent.content.splice(at, 1);
            }
            const next = makeItem(list.type, [right, ...rest]);
            list.content.splice(list.content.indexOf(parent) + 1, 0, next);
            return caret(right);
        }
    }

    if (parent.type === "blockquote" && !size && at === parent.content.length - 1) {
        const holder = parents.get(parent);
        const place = holder.content.indexOf(parent);
        parent.content.pop();
        holder.content.splice(parent.content.length ? place + 1 : place, parent.content.length ? 0 : 1, block);
        return caret(block);
    }

    // Return at the start of a heading makes room above it; at its end, it goes on as text.
    if (offset === 0 && size) {
        parent.content.splice(at, 0, paragraph());
        return caret(block);
    }

    const tail = piece(block.content, offset, size);
    const right = block.type === "heading" && tail.length ? heading(block.attrs.level, tail) : paragraph(tail);
    replace(block, offset, size, []);
    parent.content.splice(at + 1, 0, right);
    return caret(right);
}

function placeAfter(doc, node, added) {
    const parent = survey(doc).parents.get(node);
    parent.content.splice(parent.content.indexOf(node) + 1, 0, added);
    return caret(added);
}

// Backspace where there is nothing before the caret in its own block.
export function joinBackward(doc, sel) {
    const { block } = sel.head;
    const { leaves, parents } = survey(doc);
    const parent = parents.get(block);

    if (isItem(parent) && parent.content[0] === block) {
        return outdent(doc, caret(block));
    }
    if (parent.type === "blockquote" && parent.content[0] === block) {
        const holder = parents.get(parent);
        const place = holder.content.indexOf(parent);
        parent.content.shift();
        holder.content.splice(place, parent.content.length ? 0 : 1, block);
        return caret(block);
    }

    const before = leaves[leaves.indexOf(block) - 1];
    const cell = node => closest(parents, node, isCell);
    if (!before || cell(before) !== cell(block)) {
        if (block.type === "paragraph") {
            return null;
        }
        return setBlock(doc, caret(block), "paragraph");
    }
    if (isVoid(before)) {
        remove(doc, before);
        return caret(block);
    }
    if (!sizeOfBlock(before) && !isItem(parents.get(before))) {
        remove(doc, before);
        return caret(block);
    }
    return merge(doc, before, block);
}

export function joinForward(doc, sel) {
    const { block, offset } = sel.head;
    const { leaves, parents } = survey(doc);
    const next = leaves[leaves.indexOf(block) + 1];
    const cell = node => closest(parents, node, isCell);
    if (!next || cell(next) !== cell(block)) {
        return null;
    }
    if (isVoid(next)) {
        remove(doc, next);
        return caret(block, offset);
    }
    return merge(doc, block, next);
}

function merge(doc, into, from) {
    const at = sizeOfBlock(into);
    into.content = joined([...into.content, ...fitted(into, from.content)]);
    remove(doc, from);
    normalise(doc);
    return caret(into, at);
}

// Rules, images, tables and what is pasted

// Puts blocks in at a place: in the middle of a line they part it, and text at either end
// of them runs on from the text it lands against.
export function insertBlocks(doc, sel, added) {
    const { block, offset } = removeRange(doc, sel).head;
    if (!added.length) {
        return caret(block, offset);
    }

    if (block.type === "codeBlock") {
        const text = added.flatMap(node => survey({ type: "doc", content: [node] }).blocks).map(textOf).join("\n");
        return insertText(doc, caret(block, offset), text);
    }

    if (added.length === 1 && added[0].type === "paragraph") {
        const { content } = added[0];
        replace(block, offset, offset, content);
        return caret(block, offset + sizeOfBlock(added[0]));
    }

    const { parents } = survey(doc);
    const parent = parents.get(block);
    const size = sizeOfBlock(block);

    // Items pasted into a list join it.
    if (isItem(parent) && added.every(isList)) {
        const list = parents.get(parent);
        const items = added.flatMap(l => l.content).map(item => asItem(item, list.type));
        const place = list.content.indexOf(parent);
        const replaces = !size && parent.content.length === 1;
        list.content.splice(replaces ? place : place + 1, replaces ? 1 : 0, ...items);
        const end = survey({ type: "doc", content: [items.at(-1)] }).blocks.at(-1);
        return caret(end, sizeOfBlock(end));
    }

    const tail = piece(block.content, offset, size);
    const blocks = [...added];
    let at = parent.content.indexOf(block) + 1;
    const keepsFirst = isItem(parent) && at === 1;
    if (blocks[0].type === "paragraph" && offset) {
        replace(block, offset, size, blocks.shift().content);
    } else {
        replace(block, offset, size, []);
    }
    if (!sizeOfBlock(block) && !keepsFirst) {
        parent.content.splice(--at, 1);
    }

    let end = blocks.length ? survey({ type: "doc", content: [blocks.at(-1)] }).blocks.at(-1) : block;
    let place = end ? sizeOfBlock(end) : 0;
    if (tail.length) {
        if (end?.type === "paragraph" && (!blocks.length || blocks.at(-1) === end)) {
            end.content = joined([...end.content, ...tail]);
        } else {
            const rest = paragraph(tail);
            blocks.push(rest);
            if (!end) {
                end = rest;
                place = 0;
            }
        }
    }
    parent.content.splice(at, 0, ...blocks);

    if (!end) {
        end = blocksAfter(doc, blocks.at(-1));
        place = 0;
    }
    normalise(doc);
    return caret(end, place);
}

// Where the text goes on after something that holds none, or after a table.
function blocksAfter(doc, node) {
    const parent = survey(doc).parents.get(node);
    const next = parent.content[parent.content.indexOf(node) + 1];
    if (next && isTextBlock(next)) {
        return next;
    }
    const line = paragraph();
    parent.content.splice(parent.content.indexOf(node) + 1, 0, line);
    return line;
}

export function insertRule(doc, sel) {
    const rule = { type: "horizontalRule" };
    insertBlocks(doc, sel, [rule]);
    return caret(blocksAfter(doc, rule));
}

const IMAGE_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const DESCRIPTION_LENGTH = 200;

// An image as a document keeps it: the id of its file, and what it shows in words. Null
// for anything that is not the id of a file.
export function image(id, alt = null) {
    if (typeof id !== "string" || !IMAGE_ID.test(id)) {
        return null;
    }
    const described = typeof alt === "string" ? alt.replace(/[\u0000-\u001f\u007f-\u009f]+/g, " ").trim().slice(0, DESCRIPTION_LENGTH) : "";
    return { type: "image", attrs: { id: id.toLowerCase(), alt: described || null } };
}

// The files a document's images show, each once.
export const imagesIn = doc => [...new Set(survey(doc).leaves.filter(leaf => leaf.type === "image").map(leaf => leaf.attrs.id))];

// An image stands on a line of its own. In a block of code it goes after the block.
export function insertImage(doc, sel, id, alt = null) {
    const made = image(id, alt);
    if (!made) {
        return null;
    }
    const { block, offset } = removeRange(doc, sel).head;
    if (block.type === "codeBlock") {
        const parent = survey(doc).parents.get(block);
        parent.content.splice(parent.content.indexOf(block) + 1, 0, made);
    } else {
        insertBlocks(doc, caret(block, offset), [made]);
    }
    return caret(blocksAfter(doc, made));
}

export function insertTable(doc, sel, rows = 3, columns = 3) {
    if (around(doc, sel, isCell)) {
        return null;
    }
    const table = {
        type: "table",
        content: Array.from({ length: rows }, (_, r) => ({ type: "tableRow", content: Array.from({ length: columns }, () => makeCell(r === 0)) })),
    };
    insertBlocks(doc, caret(sel.head.block, sel.head.offset), [table]);
    blocksAfter(doc, table);
    return caret(table.content[0].content[0].content[0]);
}

export function tableAt(doc, sel) {
    const { parents } = survey(doc);
    const cell = closest(parents, sel.head.block, isCell);
    if (!cell) {
        return null;
    }
    const row = parents.get(cell);
    const table = parents.get(row);
    return {
        table,
        row: table.content.indexOf(row),
        column: row.content.indexOf(cell),
        rows: table.content.length,
        columns: row.content.length,
        hasHeader: table.content[0].content.every(c => c.type === "tableHeader"),

        // Cells joined together elsewhere are kept, but rows and columns then no longer line up.
        isPlain: table.content.every(r => r.content.length === row.content.length
            && r.content.every(c => (c.attrs?.colspan ?? 1) === 1 && (c.attrs?.rowspan ?? 1) === 1)),
    };
}

export function changeTable(doc, sel, change) {
    const at = tableAt(doc, sel);
    if (!at || !at.isPlain && change !== "removeTable") {
        return null;
    }
    const { table, row, column } = at;
    const start = (r, c) => caret(survey({ type: "doc", content: [table.content[r].content[c]] }).blocks[0]);
    const addRow = place => {
        table.content.splice(place, 0, { type: "tableRow", content: Array.from({ length: at.columns }, () => makeCell()) });
        return start(place, column);
    };
    const addColumn = place => {
        table.content.forEach(r => r.content.splice(place, 0, makeCell(r.content[Math.max(place - 1, 0)].type === "tableHeader")));
        return start(row, place);
    };

    switch (change) {
        case "rowAbove":
            return addRow(row);
        case "rowBelow":
            return addRow(row + 1);
        case "columnBefore":
            return addColumn(column);
        case "columnAfter":
            return addColumn(column + 1);
        case "removeRow":
            if (at.rows > 1) {
                table.content.splice(row, 1);
                return start(Math.min(row, at.rows - 2), column);
            }
            return changeTable(doc, sel, "removeTable");
        case "removeColumn":
            if (at.columns > 1) {
                table.content.forEach(r => r.content.splice(column, 1));
                return start(row, Math.min(column, at.columns - 2));
            }
            return changeTable(doc, sel, "removeTable");
        case "header":
            table.content[0].content.forEach(c => { c.type = at.hasHeader ? "tableCell" : "tableHeader"; });
            return sel;
        case "removeTable": {
            const after = blocksAfter(doc, table);
            remove(doc, table);
            return caret(after);
        }
        default:
            return null;
    }
}

// The tab key in a table: the next cell or the one before, and a new row after the last.
export function nextCell(doc, sel, backward = false) {
    const at = tableAt(doc, sel);
    if (!at) {
        return null;
    }
    const cells = at.table.content.flatMap(r => r.content);
    const { parents } = survey(doc);
    const next = cells.indexOf(closest(parents, sel.head.block, isCell)) + (backward ? -1 : 1);
    if (next < 0) {
        return sel;
    }
    if (next === cells.length) {
        if (!at.isPlain) {
            return sel;
        }
        changeTable(doc, sel, "rowBelow");
        return caret(at.table.content.at(-1).content[0].content[0]);
    }
    const block = survey({ type: "doc", content: [cells[next]] }).blocks[0];
    return { anchor: { block, offset: 0 }, head: { block, offset: sizeOfBlock(block) } };
}

// What someone types at the start of a line to shape it, once they type a space after it.
export function shapeFromTyping(doc, sel) {
    const { block, offset } = sel.head;
    if (block.type !== "paragraph" || !isCollapsed(sel)) {
        return null;
    }
    const typed = textOf(block).slice(0, offset);
    const inList = isItem(survey(doc).parents.get(block));
    const shape =
        /^#{1,3}$/.test(typed) && !inList ? () => setBlock(doc, caret(block), "heading", { level: typed.length })
        : /^[-*]$/.test(typed) && !inList ? () => toggleList(doc, caret(block), "bulletList")
        : /^1[.)]$/.test(typed) && !inList ? () => toggleList(doc, caret(block), "orderedList")
        : /^\[[ x]?\]$/.test(typed) && !inList ? () => toggleList(doc, caret(block), "taskList")
        : typed === ">" && !inList ? () => toggleQuote(doc, caret(block))
        : typed === "```" && !inList ? () => setBlock(doc, caret(block), "codeBlock")
        : null;
    if (!shape) {
        return null;
    }
    replace(block, 0, offset, []);
    shape();
    if (typed === "[x]") {
        toggleTask(doc, block);
    }
    return caret(block);
}

// Inline comments

export function hasComment(doc, threadId) {
    return survey(doc).blocks.some(b => b.content.some(n => marksOf(n).some(m => m.type === "comment" && m.attrs.threadId === threadId)));
}

export function selectedText(doc, sel) {
    return [...parts(doc, sel)].map(({ block, start, end }) => textOf({ content: piece(block.content, start, end) })).join("\n");
}
