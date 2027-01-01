// Between the editor's document and the elements of the page it is drawn as.
import * as model from "./model.js";

const COLOURS = new Set(["grey", "brown", "orange", "yellow", "green", "blue", "purple", "pink", "red"]);
const MARK_TAGS = { bold: "strong", italic: "em", underline: "u", strike: "s", code: "code", subscript: "sub", superscript: "sup" };
const TAG_MARKS = {
    STRONG: "bold", B: "bold", EM: "italic", I: "italic", U: "underline", INS: "underline", S: "strike", DEL: "strike",
    STRIKE: "strike", CODE: "code", TT: "code", KBD: "code", SUB: "subscript", SUP: "superscript",
};

// What is said in place of an image that cannot be shown, by the state of its file.
const IMAGE_NOTES = {
    loading: "imageLoading", checking: "imageChecking", harmful: "imageHarmful", unchecked: "imageUnchecked",
    missing: "imageMissing", offline: "imageOffline",
};

function element(tag, attributes = {}, ...children) {
    const made = document.createElement(tag);
    for (const [name, value] of Object.entries(attributes)) {
        if (value !== null && value !== undefined && value !== false) {
            made.setAttribute(name, value === true ? "" : value);
        }
    }
    made.append(...children);
    return made;
}

// Draws a document into an element and remembers which element each text block went to.
// An image is drawn from what is known of its file (images: its id to { state, url }), and
// as a note in words until it can be shown. The pictures drawn stay with the drawing from
// one time to the next, so that an image is fetched once and not at every change.
export class Drawing {
    constructor(root, words) {
        this.root = root;
        this.words = words;
        this.blocks = new Map();
        this.elements = new Map();
        this.images = new Map();
        this.pictures = new Map();
        this.onPictureFailed = () => {};
    }

    draw(doc, editable) {
        this.editable = editable;
        this.blocks.clear();
        this.elements.clear();
        this.spare = this.pictures;
        this.pictures = new Map();
        this.root.replaceChildren(...doc.content.map(node => this.#node(node)));
        this.spare = null;
    }

    #node(node) {
        const children = () => node.content.map(child => this.#node(child));
        switch (node.type) {
            case "paragraph":
                return this.#textBlock(node, element("p"));
            case "heading":
                return this.#textBlock(node, element(`h${node.attrs?.level ?? 1}`));
            case "codeBlock":
                return this.#textBlock(node, element("pre", { "data-language": node.attrs?.language }));
            case "horizontalRule":
                return element("div", { class: "rt-rule", contenteditable: "false" }, element("hr"));
            case "image":
                return this.#image(node);
            case "blockquote":
                return element("blockquote", {}, ...children());
            case "bulletList":
                return element("ul", {}, ...children());
            case "orderedList":
                return element("ol", { start: node.attrs?.start ?? 1, type: node.attrs?.type }, ...children());
            case "taskList":
                return element("ul", { class: "rt-tasks" }, ...children());
            case "listItem":
                return element("li", {}, ...children());
            case "taskItem":
                return this.#task(node, children());
            case "table":
                return element("div", { class: "rt-table" }, element("table", {}, element("tbody", {}, ...children())));
            case "tableRow":
                return element("tr", {}, ...children());
            case "tableHeader":
            case "tableCell":
                return this.#cell(node, children());
            default:
                return element("div", {}, ...(node.content ? children() : []));
        }
    }

    #image(node) {
        const frame = element("div", {
            class: "rt-image", contenteditable: "false", "data-image": String(node.attrs?.id ?? "").toLowerCase(), "data-alt": node.attrs?.alt,
        });
        this.#fill(frame);
        return frame;
    }

    #stateOf(id) {
        const known = this.images.get(id);
        if (known?.state === "ready") {
            return known.url ? "ready" : "missing";
        }
        return IMAGE_NOTES[known?.state] ? known.state : "loading";
    }

    #fill(frame) {
        const id = frame.dataset.image;
        const state = this.#stateOf(id);
        frame.dataset.state = state;
        if (state === "ready") {
            frame.replaceChildren(this.#picture(id, this.images.get(id).url, frame.dataset.alt ?? ""));
            return;
        }
        const words = this.words[IMAGE_NOTES[state]] ?? "";
        const note = element("span", { class: "rt-image-note", role: "img", "aria-label": [frame.dataset.alt, words].filter(Boolean).join(": ") }, words);
        frame.replaceChildren(note);
    }

    // While the document is drawn again, a picture it already showed is used again.
    #picture(id, url, alt) {
        const spare = this.spare?.get(id) ?? [];
        const at = spare.findIndex(made => made.dataset.from === url);
        const made = at >= 0 ? spare.splice(at, 1)[0] : this.#fetched(id, url, alt);
        this.pictures.set(id, [...(this.pictures.get(id) ?? []), made]);
        return made;
    }

    #fetched(id, url, alt) {
        const made = element("img", { alt, draggable: "false", decoding: "async", referrerpolicy: "no-referrer", "data-from": url });
        made.addEventListener("error", () => {
            this.pictures.set(id, (this.pictures.get(id) ?? []).filter(other => other !== made));
            if (made.isConnected && this.images.get(id)?.url === url) {
                this.onPictureFailed(id);
            }
        });
        made.src = url;
        return made;
    }

    // Draws the images again where what is known of them has changed.
    showImages() {
        for (const frame of this.root.querySelectorAll("[data-image]")) {
            const state = this.#stateOf(frame.dataset.image);
            const shown = frame.querySelector("img")?.dataset.from;
            if (frame.dataset.state !== state || state === "ready" && shown !== this.images.get(frame.dataset.image).url) {
                this.#fill(frame);
            }
        }
    }

    #task(node, children) {
        const checked = node.attrs?.checked === true;
        const box = element("button", {
            type: "button", role: "checkbox", class: "rt-check", "aria-checked": String(checked), contenteditable: "false",
            "aria-label": this.words.taskDone, disabled: !this.editable, tabindex: "-1",
        });
        return element("li", { class: checked ? "rt-done" : null }, box, element("div", {}, ...children));
    }

    #cell(node, children) {
        const { colspan, rowspan, colwidth } = node.attrs ?? {};
        const made = element(node.type === "tableHeader" ? "th" : "td", {
            colspan: colspan > 1 ? colspan : null, rowspan: rowspan > 1 ? rowspan : null,
            "data-colwidth": colwidth ? JSON.stringify(colwidth) : null,
        }, ...children);
        if (colwidth?.every(width => width > 0)) {
            made.style.minWidth = `${colwidth.reduce((sum, width) => sum + width, 0)}px`;
        }
        return made;
    }

    #textBlock(block, made) {
        this.blocks.set(made, block);
        this.elements.set(block, made);
        this.drawText(block);
        return made;
    }

    drawText(block) {
        const made = this.elements.get(block);
        made.replaceChildren(...block.content.map(inline));
        this.padEnd(made);
        made.classList.toggle("rt-empty", !block.content.length);
    }

    // A line that ends in nothing has no height, and a break at the end of a block no line
    // after it, so a browser needs one more there. Reading leaves the last one out.
    padEnd(made) {
        const last = lastLeaf(made);
        if (!last || last.nodeName === "BR" && !last.dataset.end || last.nodeType === Node.TEXT_NODE && /\n$/.test(last.data)) {
            made.append(element("br", { "data-end": true }));
        }
    }

    // Takes in what was typed into one block.
    readText(block) {
        const made = this.elements.get(block);
        block.content = readInline(made, block.type === "codeBlock");
        made.classList.toggle("rt-empty", !block.content.length);
        if (!made.childNodes.length) {
            this.padEnd(made);
        }
    }

    blockAt(node) {
        for (let at = node; at && at !== this.root; at = at.parentNode) {
            const block = this.blocks.get(at);
            if (block) {
                return block;
            }
        }
        return null;
    }

    // A place on the page as a place in the document, or null for one outside it.
    toModel(node, offset) {
        if (!this.root.contains(node)) {
            return null;
        }
        const block = this.blockAt(node);
        if (block) {
            return { block, offset: Math.min(offsetWithin(this.elements.get(block), node, offset), model.sizeOfBlock(block)) };
        }

        // Between blocks: the one that follows, or the last there is.
        const point = document.createRange();
        point.setStart(node, offset);
        for (const [made, following] of this.blocks) {
            if (point.comparePoint(made, 0) >= 0) {
                return { block: following, offset: 0 };
            }
        }
        const last = [...this.blocks.values()].at(-1);
        return last ? { block: last, offset: model.sizeOfBlock(last) } : null;
    }

    toPage({ block, offset }) {
        const made = this.elements.get(block);
        let left = offset;
        const walker = document.createTreeWalker(made, NodeFilter.SHOW_TEXT | NodeFilter.SHOW_ELEMENT);
        for (let node = walker.nextNode(); node; node = walker.nextNode()) {
            if (node.nodeType === Node.TEXT_NODE) {
                if (left <= node.length) {
                    return [node, left];
                }
                left -= node.length;
            } else if (node.nodeName === "BR") {
                if (left === 0) {
                    return [node.parentNode, [...node.parentNode.childNodes].indexOf(node)];
                }
                left -= node.dataset.end ? 0 : 1;
            }
        }
        return [made, made.childNodes.length];
    }
}

function lastLeaf(node) {
    let at = node;
    while (at.lastChild) {
        at = at.lastChild;
    }
    return at === node ? null : at;
}

function offsetWithin(made, node, offset) {
    let count = 0;
    const add = at => {
        if (at.nodeType === Node.TEXT_NODE) {
            count += at.length;
        } else if (at.nodeName === "BR") {
            count += at.dataset.end ? 0 : 1;
        } else {
            at.childNodes.forEach(add);
        }
    };
    const visit = at => {
        if (at === node) {
            if (at.nodeType === Node.TEXT_NODE) {
                count += offset;
            } else {
                [...at.childNodes].slice(0, offset).forEach(add);
            }
            return true;
        }
        if (!at.contains(node)) {
            add(at);
            return false;
        }
        return [...at.childNodes].some(visit);
    };
    visit(made);
    return count;
}

function inline(node) {
    let made = node.type === "hardBreak" ? element("br") : document.createTextNode(node.text);
    for (const mark of [...(node.marks ?? [])].reverse()) {
        made = wrapped(mark, made);
    }
    return made;
}

function wrapped(mark, inner) {
    switch (mark.type) {
        case "link":
            // Only what a reader would follow: the server refuses any other address, and so
            // does this.
            return element("a", { href: model.readAddress(mark.attrs?.href ?? ""), target: "_blank", rel: "noopener noreferrer nofollow" }, inner);
        case "textStyle":
            return element("span", { "data-colour": mark.attrs?.color }, inner);
        case "highlight":
            return element("mark", { "data-colour": mark.attrs?.color }, inner);
        case "comment":
            return element("span", { class: "rt-comment", "data-thread": mark.attrs?.threadId }, inner);
        default:
            return element(MARK_TAGS[mark.type] ?? "span", {}, inner);
    }
}

// Reading elements back: what was typed into a block, or what was pasted from anywhere.

function readInline(made, isCode) {
    const content = [];
    collectInline(made, [], content, isCode);
    return tidy(content, isCode);
}

function tidy(content, isCode) {
    const block = { type: isCode ? "codeBlock" : "paragraph", content };
    return model.read({ type: "doc", content: [block] }).content[0].content;
}

function collectInline(parent, marks, content, isCode) {
    for (const node of parent.childNodes) {
        if (node.nodeType === Node.TEXT_NODE) {
            if (node.data) {
                content.push({ type: "text", ...(marks.length && !isCode ? { marks } : {}), text: node.data });
            }
        } else if (node.nodeName === "BR") {
            if (!node.dataset.end && !(node === lastLeaf(parent) && isLastIn(node))) {
                content.push(isCode ? { type: "text", text: "\n" } : { type: "hardBreak" });
            }
        } else if (node.nodeType === Node.ELEMENT_NODE) {
            collectInline(node, marksOf(node, marks), content, isCode);
        }
    }
}

// A break a browser left at the end of a block so that the block has height.
function isLastIn(node) {
    for (let at = node; at && !isBlockElement(at); at = at.parentNode) {
        if (at.nextSibling) {
            return false;
        }
    }
    return true;
}

function marksOf(node, marks) {
    let found = marks;
    const tag = TAG_MARKS[node.nodeName];
    const weight = node.style?.fontWeight ?? "";
    if (tag && !(tag === "bold" && (weight === "normal" || weight === "400"))) {
        found = model.withMark(found, tag);
    }
    if (node.nodeName === "A") {
        const href = model.readAddress(node.getAttribute("href") ?? "");
        if (href) {
            found = model.withMark(found, "link", model.linkAttributes(href));
        }
    }
    const colour = node.dataset?.colour;
    if (COLOURS.has(colour)) {
        found = model.withMark(found, node.nodeName === "MARK" ? "highlight" : "textStyle", { color: colour });
    } else if (node.nodeName === "MARK") {
        found = model.withMark(found, "highlight", { color: "yellow" });
    }
    if (node.dataset?.thread) {
        found = model.withMark(found, "comment", { threadId: node.dataset.thread });
    }
    if (node.style) {
        if (weight === "bold" || Number(weight) >= 600) {
            found = model.withMark(found, "bold");
        }
        if (node.style.fontStyle === "italic") {
            found = model.withMark(found, "italic");
        }
        const line = node.style.textDecorationLine || node.style.textDecoration || "";
        if (line.includes("underline") && node.nodeName !== "A") {
            found = model.withMark(found, "underline");
        }
        if (line.includes("line-through")) {
            found = model.withMark(found, "strike");
        }
    }
    return found;
}

const BLOCK_ELEMENTS = new Set([
    "ADDRESS", "ARTICLE", "ASIDE", "BLOCKQUOTE", "BODY", "DD", "DIV", "DL", "DT", "FIGCAPTION", "FIGURE", "FOOTER", "FORM",
    "H1", "H2", "H3", "H4", "H5", "H6", "HEADER", "HR", "LI", "MAIN", "NAV", "OL", "P", "PRE", "SECTION", "TABLE", "TBODY",
    "TD", "TFOOT", "TH", "THEAD", "TR", "UL",
]);
const IGNORED = new Set(["SCRIPT", "STYLE", "HEAD", "TITLE", "META", "LINK", "TEMPLATE", "NOSCRIPT", "SVG", "BUTTON", "INPUT", "SELECT", "TEXTAREA", "COLGROUP", "CAPTION"]);
const isBlockElement = node => BLOCK_ELEMENTS.has(node.nodeName);

// What was copied from a page, a document or this editor, as blocks of a document. Only
// what a document can hold comes through. A passage's comments stay with the passage they
// were made on, and an image comes through only where it is one of this document's own
// (isOwnImage), since a file's id is all that a document holds of it.
export function readPasted(html, isOwnImage = () => false) {
    const page = new DOMParser().parseFromString(html, "text/html");
    page.querySelectorAll("[data-thread]").forEach(node => node.removeAttribute("data-thread"));
    page.querySelectorAll("[data-image]").forEach(node => {
        if (!isOwnImage(node.dataset.image.toLowerCase())) {
            node.remove();
        }
    });
    return model.write(model.read({ type: "doc", content: readBlocks(page.body, []) })).content ?? [];
}

// The document as the page has it, for when a browser has changed more than one block of it.
export const readDrawn = root => model.read({ type: "doc", content: readBlocks(root, []) });

// Line ends and runs of spaces in a page's source are one space to a reader.
const collapse = text => text.replace(/[\t\n\r ]+/g, " ");

function readBlocks(parent, marks) {
    const blocks = [];
    let line = [];

    const endLine = () => {
        const first = line[0];
        if (first?.type === "text") {
            first.text = first.text.trimStart();
        }
        const last = line.at(-1);
        if (last?.type === "text") {
            last.text = last.text.trimEnd();
        }
        line = tidy(line, false);
        if (line.length) {
            blocks.push(model.paragraph(line));
        }
        line = [];
    };

    const visit = (node, held) => {
        if (node.nodeType === Node.TEXT_NODE) {
            const text = collapse(node.data);
            if (text.trim() || line.length) {
                line.push({ type: "text", ...(held.length ? { marks: held } : {}), text });
            }
            return;
        }
        if (node.nodeType !== Node.ELEMENT_NODE || IGNORED.has(node.nodeName.toUpperCase())) {
            return;
        }
        if (node.nodeName === "BR") {
            if (!node.dataset.end && !isLastIn(node)) {
                line.push({ type: "hardBreak" });
            }
            return;
        }
        if (!isBlockElement(node)) {
            node.childNodes.forEach(child => visit(child, marksOf(node, held)));
            return;
        }
        endLine();
        blocks.push(...readBlock(node, held));
    };

    parent.childNodes.forEach(child => visit(child, marks));
    endLine();
    return blocks;
}

function readBlock(node, marks) {
    const heading = /^H([1-6])$/.exec(node.nodeName);
    if (heading) {
        return readBlocks(node, marks.filter(m => m.type !== "bold")).map(block =>
            block.type === "paragraph" ? model.heading(Number(heading[1]), block.content) : block);
    }
    if (node.dataset.image !== undefined) {
        const image = model.image(node.dataset.image, node.dataset.alt);
        return image ? [image] : [];
    }
    switch (node.nodeName) {
        case "HR":
            return [{ type: "horizontalRule" }];
        case "PRE":
            return [{ type: "codeBlock", attrs: { language: null }, content: tidy([{ type: "text", text: codeText(node) }], true) }];
        case "BLOCKQUOTE":
            return holding("blockquote", readBlocks(node, marks));
        case "UL":
        case "OL":
            return readList(node, marks);
        case "TABLE":
            return readTable(node, marks);
        default:
            return readBlocks(node, marks);
    }
}

const holding = (type, content) => content.length ? [{ type, content }] : [];

function codeText(node) {
    let text = "";
    const visit = at => {
        if (at.nodeType === Node.TEXT_NODE) {
            text += at.data;
        } else if (at.nodeName === "BR") {
            text += at.dataset.end ? "" : "\n";
        } else {
            at.childNodes.forEach(visit);
        }
    };
    visit(node);
    return text.replace(/\n$/, "");
}

function readList(node, marks) {
    const isTasks = node.classList.contains("rt-tasks");
    const items = [];
    for (const child of node.children) {
        if (child.nodeName === "LI") {
            const content = readBlocks(child, marks).map((block, i) => i === 0 && block.type !== "paragraph" && model.isTextBlock(block) ? model.paragraph(block.content) : block);
            items.push(isTasks
                ? { type: "taskItem", attrs: { checked: child.classList.contains("rt-done") }, content }
                : { type: "listItem", content });
        } else if (child.nodeName === "UL" || child.nodeName === "OL") {
            // A list straight inside a list, as some programs write one that is nested.
            const nested = readList(child, marks);
            (items.at(-1) ?? items[items.push({ type: "listItem", content: [model.paragraph()] }) - 1]).content.push(...nested);
        }
    }
    if (!items.length) {
        return [];
    }
    const start = Number(node.getAttribute("start") ?? 1);
    return [isTasks ? { type: "taskList", content: items }
        : node.nodeName === "OL" ? { type: "orderedList", attrs: { start: Number.isInteger(start) && start >= 0 ? Math.min(start, 1_000_000) : 1, type: null }, content: items }
        : { type: "bulletList", content: items }];
}

function readTable(node, marks) {
    const span = (cell, name) => Math.min(Math.max(Number(cell.getAttribute(name)) || 1, 1), 1000);
    const rows = [...node.rows].map(row => ({
        type: "tableRow",
        content: [...row.cells].map(cell => ({
            type: cell.nodeName === "TH" ? "tableHeader" : "tableCell",
            attrs: { colspan: span(cell, "colspan"), rowspan: span(cell, "rowspan"), colwidth: null },
            // A table inside a table comes through as its text.
            content: readBlocks(cell, marks).flatMap(block => block.type === "table"
                ? model.survey({ type: "doc", content: [block] }).blocks : [block]),
        })),
    })).filter(row => row.content.length);
    return holding("table", rows);
}
