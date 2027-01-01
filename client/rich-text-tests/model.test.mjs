import { test } from "node:test";
import assert from "node:assert/strict";
import * as m from "../Bloop.Client.Browser/wwwroot/rich-text/model.js";

const t = (text, ...marks) => marks.length ? { type: "text", marks: marks.map(type => ({ type })), text } : { type: "text", text };
const p = (...content) => ({ type: "paragraph", content: content.map(c => typeof c === "string" ? t(c) : c) });
const h = (level, text) => ({ type: "heading", attrs: { level }, content: [t(text)] });
const li = (...content) => ({ type: "listItem", content: content.map(c => typeof c === "string" ? p(c) : c) });
const ul = (...items) => ({ type: "bulletList", content: items });
const quote = (...content) => ({ type: "blockquote", content });
const doc = (...content) => m.read({ type: "doc", content });
const blocks = d => m.survey(d).blocks;
const sel = (a, from, b, to) => ({ anchor: { block: a, offset: from }, head: { block: b, offset: to } });
const at = (d, i, offset = 0) => m.caret(blocks(d)[i], offset);
const all = (d, i, j = i) => sel(blocks(d)[i], 0, blocks(d)[j], m.sizeOfBlock(blocks(d)[j]));

// The document in short: marks in <>, blocks by their first letters.
const short = node => {
    switch (node.type) {
        case "doc": return node.content.map(short).join(" ");
        case "text": return (node.marks ?? []).map(x => `<${x.type}${x.attrs?.color ? ":" + x.attrs.color : ""}>`).join("") + node.text;
        case "hardBreak": return "/";
        case "paragraph": return `p(${node.content.map(short).join("|")})`;
        case "heading": return `h${node.attrs.level}(${node.content.map(short).join("|")})`;
        case "codeBlock": return `code(${node.content.map(short).join("|")})`;
        case "horizontalRule": return "hr";
        case "image": return `img(${node.attrs.id.slice(-2)}${node.attrs.alt ? ":" + node.attrs.alt : ""})`;
        case "taskItem": return `${node.attrs.checked ? "[x]" : "[ ]"}(${node.content.map(short).join(" ")})`;
        case "listItem": return `li(${node.content.map(short).join(" ")})`;
        default: return `${{ bulletList: "ul", orderedList: "ol", taskList: "tl", blockquote: "quote", table: "table", tableRow: "tr", tableHeader: "th", tableCell: "td" }[node.type]}(${node.content.map(short).join(" ")})`;
    }
};
const is = (d, expected) => assert.equal(short(d), expected);
const caretIs = (d, s, i, offset) => {
    assert.equal(blocks(d).indexOf(s.head.block), i);
    assert.equal(s.head.offset, offset);
};

test("reads and writes a body without changing it", () => {
    const body = { type: "doc", content: [{ type: "paragraph" }, h(2, "Title"), ul(li("a")), { type: "horizontalRule" }] };
    assert.deepEqual(m.write(m.read(body)), body);
});

test("marks part of the text, and takes the mark off again", () => {
    const d = doc(p("one two"));
    const s = sel(blocks(d)[0], 4, blocks(d)[0], 7);
    m.toggleMark(d, s, "bold");
    is(d, "p(one |<bold>two)");
    m.toggleMark(d, s, "bold");
    is(d, "p(one two)");
});

test("marks text across blocks, whichever way it was chosen, and not code", () => {
    const d = doc(p("one"), { type: "codeBlock", attrs: { language: null }, content: [t("x")] }, p("two"));
    m.toggleMark(d, sel(blocks(d)[2], 1, blocks(d)[0], 1), "italic");
    is(d, "p(o|<italic>ne) code(x) p(<italic>t|wo)");
});

test("a colour takes the place of the one before", () => {
    const d = doc(p("one"));
    m.setMark(d, all(d, 0), "textStyle", { color: "red" });
    m.setMark(d, all(d, 0), "textStyle", { color: "blue" });
    is(d, "p(<textStyle:blue>one)");
    m.clearMark(d, all(d, 0), "textStyle");
    is(d, "p(one)");
});

test("raised and lowered letters, and code, stand alone", () => {
    const d = doc(p("one"));
    m.toggleMark(d, all(d, 0), "subscript");
    m.toggleMark(d, all(d, 0), "superscript");
    is(d, "p(<superscript>one)");
    m.toggleMark(d, all(d, 0), "code");
    is(d, "p(<code>one)");
});

test("text typed after a link is not part of it", () => {
    const link = { type: "link", attrs: m.linkAttributes("https://a.example") };
    const d = doc(p({ type: "text", text: "link", marks: [link] }));
    assert.deepEqual(m.marksForTyping(blocks(d)[0], 4), []);
    assert.equal(m.marksForTyping(blocks(d)[0], 2)[0].type, "link");
    assert.deepEqual(m.linkAround(at(d, 0, 1)).sel.head.offset, 4);
});

test("reads addresses as people type them, and refuses others", () => {
    assert.equal(m.readAddress("bloop.example/a"), "https://bloop.example/a");
    assert.equal(m.readAddress("localhost:5000/a"), "https://localhost:5000/a");
    assert.equal(m.readAddress("a@b.example"), "mailto:a@b.example");
    assert.equal(m.readAddress(" http://x.example "), "http://x.example");
    for (const bad of ["", "javascript:alert(1)", "data:text/html,x", "a b", "mailto:a@b.example?attach=x", "file:///etc"]) {
        assert.equal(m.readAddress(bad), null, bad);
    }
});

test("return splits a paragraph, and after a heading goes on as text", () => {
    const d = doc(p("onetwo"), h(1, "Head"));
    caretIs(d, m.splitBlock(d, at(d, 0, 3)), 1, 0);
    m.splitBlock(d, at(d, 2, 4));
    is(d, "p(one) p(two) h1(Head) p()");
});

test("return at the start of a heading makes room above it", () => {
    const d = doc(h(1, "Head"));
    const s = m.splitBlock(d, at(d, 0));
    is(d, "p() h1(Head)");
    caretIs(d, s, 1, 0);
});

test("return in a list makes an item, which keeps what was nested under it", () => {
    const d = doc(ul(li("onetwo", ul(li("in")))));
    m.splitBlock(d, at(d, 0, 3));
    is(d, "ul(li(p(one)) li(p(two) ul(li(p(in)))))");
});

test("return in an empty item leaves the list, in the middle of it too", () => {
    const d = doc(ul(li("a"), li(p()), li("b")));
    const s = m.splitBlock(d, at(d, 1));
    is(d, "ul(li(p(a))) p() ul(li(p(b)))");
    caretIs(d, s, 1, 0);
});

test("return in a ticked task makes one that is not", () => {
    const d = doc({ type: "taskList", content: [{ type: "taskItem", attrs: { checked: true }, content: [p("a")] }] });
    m.splitBlock(d, at(d, 0, 1));
    is(d, "tl([x](p(a)) [ ](p()))");
});

test("return on an empty last line leaves a quote", () => {
    const d = doc(quote(p("a"), p()));
    m.splitBlock(d, at(d, 1));
    is(d, "quote(p(a)) p()");
});

test("return in code adds a line, and a second at its end leaves it", () => {
    const d = doc({ type: "codeBlock", attrs: { language: null }, content: [t("a")] });
    let s = m.splitBlock(d, at(d, 0, 1));
    is(d, "code(a\n)");
    s = m.splitBlock(d, s);
    is(d, "code(a) p()");
    caretIs(d, s, 1, 0);
});

test("indenting and bringing back out", () => {
    const d = doc(ul(li("a"), li("b"), li("c")));
    m.indent(d, all(d, 1, 2));
    is(d, "ul(li(p(a) ul(li(p(b)) li(p(c)))))");
    m.outdent(d, at(d, 1));
    is(d, "ul(li(p(a)) li(p(b) ul(li(p(c)))))");
    assert.equal(m.indent(d, at(d, 0)), null);
});

test("lists go on and off, change kind, and join the one next to them", () => {
    const d = doc(p("a"), h(2, "b"), p("c"));
    m.toggleList(d, all(d, 0, 1), "bulletList");
    is(d, "ul(li(p(a)) li(p(b))) p(c)");
    m.toggleList(d, at(d, 2), "bulletList");
    is(d, "ul(li(p(a)) li(p(b)) li(p(c)))");
    m.toggleList(d, at(d, 1), "taskList");
    is(d, "tl([ ](p(a)) [ ](p(b)) [ ](p(c)))");
    m.toggleList(d, all(d, 0, 2), "taskList");
    is(d, "p(a) p(b) p(c)");
});

test("a line of a list made a heading leaves the list", () => {
    const d = doc(ul(li("a"), li("b")));
    m.setBlock(d, at(d, 1), "heading", { level: 2 });
    is(d, "ul(li(p(a))) h2(b)");
});

test("lines made code become one piece of it, and lines again", () => {
    const d = doc(p("a"), p(t("b", "bold")));
    const s = m.setBlock(d, all(d, 0, 1), "codeBlock");
    is(d, "code(a\nb)");
    m.setBlock(d, s, "codeBlock");
    is(d, "p(a|/|b)");
});

test("quotes wrap what was chosen, a whole list included, and come off", () => {
    const d = doc(p("a"), ul(li("b")), p("c"));
    const s = all(d, 0, 1);
    m.toggleQuote(d, s);
    is(d, "quote(p(a) ul(li(p(b)))) p(c)");
    m.toggleQuote(d, s);
    is(d, "p(a) ul(li(p(b))) p(c)");
});

test("backspace at the start of a line", () => {
    const d = doc(p("a"), p("b"), { type: "horizontalRule" }, p("c"), ul(li("d")), p("e"));
    caretIs(d, m.joinBackward(d, at(d, 1)), 0, 1);
    is(d, "p(ab) hr p(c) ul(li(p(d))) p(e)");
    m.joinBackward(d, at(d, 1));
    m.joinBackward(d, at(d, 3));
    is(d, "p(ab) p(c) ul(li(p(de)))");
    m.joinBackward(d, at(d, 2));
    is(d, "p(ab) p(c) p(de)");
    assert.equal(m.joinBackward(d, at(d, 0)), null);
});

test("delete at the end of a line brings up the next", () => {
    const d = doc(p("a"), ul(li("b", ul(li("c")))));
    caretIs(d, m.joinForward(d, at(d, 0, 1)), 0, 1);
    is(d, "p(ab) ul(li(p(c)))");
});

test("takes out text across blocks, with what is between", () => {
    const d = doc(p("one"), { type: "horizontalRule" }, ul(li("two"), li("three", ul(li("four")))));
    caretIs(d, m.removeRange(d, sel(blocks(d)[0], 1, blocks(d)[2], 2)), 0, 1);
    is(d, "p(oree) ul(li(p(four)))");
});

const table = (...rows) => ({ type: "table", content: rows.map(r => ({ type: "tableRow", content: r.map(c => ({ type: "tableCell", attrs: { colspan: 1, rowspan: 1, colwidth: null }, content: [p(c)] })) })) });

test("taking out part of a table empties its cells, and all of it takes the table", () => {
    const d = doc(p("a"), table(["b", "c"]), p("d"));
    m.removeRange(d, sel(blocks(d)[1], 0, blocks(d)[2], 1));
    is(d, "p(a) table(tr(td(p()) td(p()))) p(d)");
    m.removeRange(d, sel(blocks(d)[0], 1, blocks(d)[3], 0));
    is(d, "p(ad)");
});

test("backspace does not reach out of a cell", () => {
    const d = doc(table(["a", "b"]), p("c"));
    assert.equal(m.joinBackward(d, at(d, 1)), null);
    assert.equal(m.joinBackward(d, at(d, 2)), null);
});

test("tables: rows, columns, the tab key and taking it away", () => {
    const d = doc(p("a"));
    let s = m.insertTable(d, at(d, 0, 1), 2, 2);
    is(d, "p(a) table(tr(th(p()) th(p())) tr(td(p()) td(p()))) p()");
    caretIs(d, s, 1, 0);
    s = m.changeTable(d, s, "columnAfter");
    s = m.changeTable(d, s, "rowBelow");
    assert.equal(m.tableAt(d, s).columns, 3);
    assert.equal(m.tableAt(d, s).rows, 3);
    s = m.changeTable(d, s, "removeRow");
    s = m.changeTable(d, s, "removeColumn");
    s = m.changeTable(d, s, "header");
    is(d, "p(a) table(tr(td(p()) td(p())) tr(td(p()) td(p()))) p()");
    s = m.caret(blocks(d)[4]);
    s = m.nextCell(d, s);
    assert.equal(m.tableAt(d, s).rows, 3);
    s = m.changeTable(d, s, "removeTable");
    is(d, "p(a) p()");
});

test("joined cells are kept as they are", () => {
    const wide = table(["a", "b"], ["c"]);
    wide.content[1].content[0].attrs.colspan = 2;
    const d = doc(wide);
    assert.equal(m.changeTable(d, at(d, 0), "rowBelow"), null);
});

test("what is pasted runs on from the text it lands in", () => {
    const d = doc(p("onetwo"));
    let s = m.insertBlocks(d, at(d, 0, 3), doc(p("x")).content);
    is(d, "p(onextwo)");
    caretIs(d, s, 0, 4);
    s = m.insertBlocks(d, at(d, 0, 4), doc(p("y"), h(1, "z"), p("w")).content);
    is(d, "p(onexy) h1(z) p(wtwo)");
    caretIs(d, s, 2, 1);
});

test("items pasted into a list join it, and into an empty line replace it", () => {
    const d = doc(ul(li("a")), p());
    m.insertBlocks(d, at(d, 0, 1), doc(ul(li("b"), li("c"))).content);
    is(d, "ul(li(p(a)) li(p(b)) li(p(c))) p()");
    m.insertBlocks(d, at(d, 3), doc(h(1, "T"), p("x")).content);
    is(d, "ul(li(p(a)) li(p(b)) li(p(c))) h1(T) p(x)");
});

test("a rule leaves a line to go on with", () => {
    const d = doc(p("a"));
    const s = m.insertRule(d, at(d, 0, 1));
    is(d, "p(a) hr p()");
    caretIs(d, s, 1, 0);
});

test("signs typed at the start of a line shape it", () => {
    for (const [typed, expected] of [["##", "h2(x)"], ["-", "ul(li(p(x)))"], ["1.", "ol(li(p(x)))"], ["[]", "tl([ ](p(x)))"], ["[x]", "tl([x](p(x)))"], [">", "quote(p(x))"], ["```", "code(x)"]]) {
        const d = doc(p(typed + "x"));
        m.shapeFromTyping(d, at(d, 0, typed.length));
        is(d, expected);
    }
    const d = doc(p("a-"));
    assert.equal(m.shapeFromTyping(d, at(d, 0, 2)), null);
});

test("whatever is done, every text block stays where the selection can find it", () => {
    let seed = 7;
    const next = n => (seed = (seed * 1103515245 + 12345) % 2147483648) % n;
    for (let run = 0; run < 400; run++) {
        const d = doc(p("one two"), ul(li("a", ul(li("b"), li("c"))), li("d")), quote(p("q"), ul(li("e"))), table(["f", "g"], ["h", "i"]), h(1, "head"), { type: "horizontalRule" }, p());
        for (let step = 0; step < 12; step++) {
            const bs = blocks(d);
            const a = bs[next(bs.length)], b = next(3) ? a : bs[next(bs.length)];
            const s = sel(a, next(m.sizeOfBlock(a) + 1), b, next(m.sizeOfBlock(b) + 1));
            const one = m.caret(s.head.block, s.head.offset);
            const actions = [
                () => m.splitBlock(d, s), () => m.removeRange(d, s), () => m.toggleList(d, s, ["bulletList", "orderedList", "taskList"][next(3)]),
                () => m.indent(d, s), () => m.outdent(d, s), () => m.toggleQuote(d, s), () => m.setBlock(d, s, "heading", { level: 1 + next(3) }),
                () => m.setBlock(d, s, "codeBlock"), () => m.joinBackward(d, m.caret(a)), () => m.joinForward(d, m.caret(a, m.sizeOfBlock(a))),
                () => m.insertTable(d, one, 2, 2), () => m.insertRule(d, one), () => m.toggleMark(d, s, "bold"), () => m.insertText(d, s, "zz"),
                () => m.changeTable(d, one, ["rowBelow", "columnAfter", "removeRow", "removeColumn", "removeTable", "header"][next(6)]),
                () => m.insertBlocks(d, s, doc(p("x"), ul(li("y")), p("z")).content),
            ];
            const which = next(actions.length);
            const result = actions[which]();
            if (result) {
                for (const end of [result.anchor, result.head]) {
                    assert.ok(blocks(d).includes(end.block), `run ${run} step ${step} action ${which}: lost the selection in ${short(d)}`);
                    assert.ok(end.offset <= m.sizeOfBlock(end.block), `run ${run} step ${step} action ${which}: past the end`);
                }
            }
            const check = node => {
                if (m.isItem(node)) assert.equal(node.content[0]?.type, "paragraph", `action ${which}: ${short(d)}`);
                if (m.isList(node) || node.type === "table" || node.type === "tableRow" || m.isCell(node) || node.type === "doc" || node.type === "blockquote") assert.ok(node.content.length, `action ${which} emptied ${node.type}: ${short(d)}`);
                (node.content ?? []).forEach(child => check(child));
            };
            check(d);
        }
    }
});

const FILE = "0190a1b2-0000-7000-8000-0000000000a1";
const OTHER = "0190a1b2-0000-7000-8000-0000000000b2";
const img = (id = FILE, alt = null) => ({ type: "image", attrs: { id, alt } });

test("an image is kept as the id of its file, and read and written unchanged", () => {
    const body = { type: "doc", content: [p("a"), img(FILE, "A chart"), ul(li("b", img(OTHER))), quote(img())] };
    assert.deepEqual(m.write(m.read(body)), body);
    assert.deepEqual(m.imagesIn(m.read(body)), [FILE, OTHER]);
});

test("an image is made only from the id of a file, with a short description", () => {
    assert.deepEqual(m.image(FILE.toUpperCase(), " Sales\nby month "), { type: "image", attrs: { id: FILE, alt: "Sales by month" } });
    assert.equal(m.image(FILE, "x".repeat(300)).attrs.alt.length, 200);
    assert.equal(m.image(FILE, "").attrs.alt, null);
    for (const id of ["https://example.com/a.png", "javascript:alert(1)", "", null, 7, `${FILE}"onerror="x`]) {
        assert.equal(m.image(id), null);
    }
});

test("an image goes in on a line of its own, and the text goes on after it", () => {
    let d = doc(p("one two"));
    let s = m.insertImage(d, at(d, 0, 4), FILE, "A chart");
    is(d, "p(one ) img(a1:A chart) p(two)");
    caretIs(d, s, 1, 0);

    d = doc(p("end"));
    s = m.insertImage(d, at(d, 0, 3), FILE);
    is(d, "p(end) img(a1) p()");
    caretIs(d, s, 1, 0);

    d = doc(p());
    m.insertImage(d, at(d, 0), FILE);
    is(d, "img(a1) p()");

    d = doc(p("one"), p("two"));
    m.insertImage(d, sel(blocks(d)[0], 1, blocks(d)[1], 1), FILE);
    is(d, "p(o) img(a1) p(wo)");

    d = doc(ul(li("item")));
    m.insertImage(d, at(d, 0, 4), FILE);
    is(d, "ul(li(p(item) img(a1) p()))");

    d = doc({ type: "codeBlock", attrs: { language: null }, content: [t("var x;")] });
    s = m.insertImage(d, at(d, 0, 3), FILE);
    is(d, "code(var x;) img(a1) p()");
    caretIs(d, s, 1, 0);

    d = doc(p("a"));
    assert.equal(m.insertImage(d, at(d, 0), "not-a-file"), null);
    is(d, "p(a)");
});

test("an image is removed by deleting into it or across it", () => {
    let d = doc(p("a"), img(), p("b"));
    m.joinBackward(d, at(d, 1, 0));
    is(d, "p(a) p(b)");

    d = doc(p("a"), img(), p("b"));
    const s = m.joinForward(d, at(d, 0, 1));
    is(d, "p(a) p(b)");
    caretIs(d, s, 0, 1);

    d = doc(p("one"), img(), img(OTHER), p("two"));
    m.removeRange(d, sel(blocks(d)[0], 1, blocks(d)[1], 1));
    is(d, "p(owo)");

    d = doc(img(), p());
    m.joinBackward(d, at(d, 0, 0));
    is(d, "p()");
});
