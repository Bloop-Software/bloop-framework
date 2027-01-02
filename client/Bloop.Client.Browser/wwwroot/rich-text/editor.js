// A rich-text editor and reader over ProseMirror's JSON. The app that shows it, a web view
// on a phone or the browser app around it, talks to it in messages: attach answers with the
// function that takes them, and calls post with its own.
//
// To it:   load { body, title, meta, editable, theme, surface, canComment, imageSources, openThreads, words },
//          editable { value }, meta { value }, theme { value }, openThreads { value },
//          read { id }, mark { threadId }, unmark { threadId }, reveal { threadId }, focus, showCaret, flush,
//          images { value: [{ id, state, url }] }, insertImage { id, alt }
// From it: ready, changed { title, body }, read { id, title, body, typed }, link { href },
//          comment { quote }, thread { threadId }, save, image { from }, images { ids }
//
// A document names an image by the id of its file. The app is asked where the images are
// to be had (images { ids }) and answers with each one's state: ready with an address that
// works for a while, checking, harmful, unchecked, missing or offline. The app says where
// an image can be chosen from (imageSources: "files", "photos" or both). Asked to add one
// from there (image), it has the person choose it, sends it off and answers with insertImage.
import * as model from "./model.js";
import { Drawing, readDrawn, readPasted } from "./dom.js";

const WORDS = {
    text: "Text", heading1: "Heading 1", heading2: "Heading 2", heading3: "Heading 3", quote: "Quote", code: "Code block",
    bold: "Bold", italic: "Italic", underline: "Underline", strike: "Strikethrough", inlineCode: "Code", subscript: "Subscript",
    superscript: "Superscript", clear: "Clear formatting", colour: "Colour", textColour: "Text", highlight: "Highlight", none: "None",
    bullets: "Bulleted list", numbers: "Numbered list", tasks: "Checklist", indent: "Indent", outdent: "Outdent",
    link: "Link", linkAddress: "Address", apply: "Apply", removeLink: "Remove link", linkInvalid: "Enter a web or email address",
    table: "Table", insertTable: "Insert table", rowAbove: "Row above", rowBelow: "Row below", columnBefore: "Column before",
    columnAfter: "Column after", removeRow: "Delete row", removeColumn: "Delete column", header: "Header row", removeTable: "Delete table",
    rule: "Divider", undo: "Undo", redo: "Redo", comment: "Comment", more: "More", style: "Style", formatting: "Formatting",
    title: "Title", placeholder: "Write something", document: "Document", taskDone: "Done",
    image: "Image", imageFromPhotos: "Photo library", imageFromFiles: "Choose a file", imageLoading: "Loading image", imageChecking: "Checking this image", imageHarmful: "This image was blocked",
    imageUnchecked: "This image could not be checked", imageMissing: "This image is not available",
    imageOffline: "Images show when you are online",
    grey: "Grey", brown: "Brown", orange: "Orange", yellow: "Yellow", green: "Green", blue: "Blue", purple: "Purple", pink: "Pink", red: "Red",
};

const COLOURS = ["grey", "brown", "orange", "yellow", "green", "blue", "purple", "pink", "red"];
const CHANGED_AFTER = 250;
const TYPING_PAUSE = 800;
const HISTORY_LENGTH = 200;
const HISTORY_CHARACTERS = 20_000_000;
const IMAGE_RETRIES = 2;
const IMAGE_SOURCES = ["photos", "files"];
const isApple = /Mac|iPhone|iPad/.test(navigator.platform);

// Drawn in strokes on a 24-unit square.
const ICONS = {
    undo: "M9 14 4 9l5-5M4 9h10a6 6 0 0 1 0 12h-3", redo: "m15 14 5-5-5-5M20 9H10a6 6 0 0 0 0 12h3",
    bullets: "M9 6h12M9 12h12M9 18h12M4 6h.01M4 12h.01M4 18h.01", numbers: "M10 6h11M10 12h11M10 18h11M4 4v5M3 9h2.5M3 14.5c.6-1 2.6-.9 2.5.4C5.4 16.400 3 18 3 19.500h2.800",
    tasks: "m3 6 1.500 1.500L7.500 4.500M3 17l1.500 1.500 3-3M12 6h9M12 17h9", indent: "M3 5h18M11 12h10M3 19h18M3 9l4 3-4 3",
    outdent: "M3 5h18M11 12h10M3 19h18M7 9l-4 3 4 3", link: "M10 13a5 5 0 0 0 7.500.500l3-3a5 5 0 0 0-7-7l-1.700 1.700M14 11a5 5 0 0 0-7.500-.500l-3 3a5 5 0 0 0 7 7l1.700-1.700",
    table: "M4 4h16v16H4zM4 10h16M4 15h16M12 4v16", rule: "M3 12h18", comment: "M21 15a2 2 0 0 1-2 2H8l-5 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z",
    image: "M4 5h16v14H4zM4 16l5-5 4 4 2-2 5 5M15 9h.01", down: "m7 10 5 5 5-5", clear: "M5 5h13M11 5l-3 14M15 15l5 5M20 15l-5 5", inlineCode: "m8 7-5 5 5 5M16 7l5 5-5 5",
};

function icon(name) {
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("viewBox", "0 0 24 24");
    svg.setAttribute("aria-hidden", "true");
    const path = document.createElementNS("http://www.w3.org/2000/svg", "path");
    path.setAttribute("d", ICONS[name]);
    svg.append(path);
    return svg;
}

function make(tag, className, ...children) {
    const made = document.createElement(tag);
    if (className) {
        made.className = className;
    }
    made.append(...children);
    return made;
}

class Editor {
    constructor(host, post) {
        this.post = post;
        this.words = WORDS;
        this.doc = model.emptyDocument();
        this.sel = model.caret(this.doc.content[0]);
        this.editable = false;
        this.openThreads = null;
        this.waiting = null;
        this.typed = null;
        this.buttons = [];

        this.bar = make("div", "rt-bar");
        this.bar.setAttribute("role", "toolbar");
        this.title = make("textarea", "rt-title");
        this.title.rows = 1;
        this.title.maxLength = 200;
        this.meta = make("div", "rt-meta");
        this.text = make("div", "rt-text");
        this.text.setAttribute("role", "textbox");
        this.text.setAttribute("aria-multiline", "true");
        this.page = make("div", "rt-page", this.title, this.meta, this.text);
        this.scroller = make("div", "rt-scroll", this.page);
        this.root = make("div", "rt", this.bar, this.scroller);
        host.replaceChildren(this.root);

        this.drawing = new Drawing(this.text, this.words);
        this.drawing.onPictureFailed = id => this.#pictureFailed(id);
        this.images = this.drawing.images;
        this.asked = new Set();
        this.failed = new Map();
        this.#listen();

        // It may be filled before it has a size, and a phone can be turned.
        new ResizeObserver(() => this.#fitTitle()).observe(this.meta);
    }

    receive(message) {
        switch (message.type) {
            case "load":
                return this.#load(message);
            case "editable":
                return this.#setEditable(message.value);
            case "meta":
                this.meta.textContent = message.value ?? "";
                return;
            case "theme":
                return this.#setTheme(message.value, message.surface);
            case "openThreads":
                this.openThreads = message.value && new Set(message.value);
                return this.#showThreads();
            case "read":
                return this.#read(message.id);
            case "mark":
                return this.#markPassage(message.threadId);
            case "unmark":
                return this.#unmarkPassage(message.threadId);
            case "reveal":
                return this.#reveal(message.threadId);
            case "focus":
                return this.#focusText();
            case "showCaret":
                return document.activeElement === this.text ? this.#showCaret() : undefined;
            case "flush":
                return this.#flush();
            case "images":
                return this.#showImages(message.value ?? []);
            case "insertImage":
                return void this.#apply((doc, sel) => model.insertImage(doc, sel, message.id, message.alt));
        }
    }

    // What the app shows

    #load(message) {
        clearTimeout(this.waiting);
        this.waiting = null;
        this.hasTyped = false;
        this.words = { ...WORDS, ...message.words };
        this.drawing.words = this.words;
        this.doc = model.read(message.body);
        this.sel = model.caret(model.survey(this.doc).blocks[0] ?? this.#addLine());
        this.openThreads = message.openThreads ? new Set(message.openThreads) : null;
        this.canComment = message.canComment === true;
        this.imageSources = IMAGE_SOURCES.filter(source => message.imageSources?.includes?.(source));
        this.#forgetImages();
        this.title.value = message.title ?? "";
        this.title.placeholder = this.words.title;
        this.title.setAttribute("aria-label", this.words.title);
        this.text.setAttribute("aria-label", this.words.document);
        this.text.dataset.placeholder = this.words.placeholder;
        this.meta.textContent = message.meta ?? "";
        this.#setTheme(message.theme, message.surface);
        this.history = [];
        this.redone = [];
        this.lastKind = null;
        this.#buildBar();
        this.#setEditable(message.editable === true);
        this.#record("load");
        if (!message.keepPlace) {
            this.scroller.scrollTop = 0;
        }
    }

    #setTheme(theme, surface) {
        this.root.dataset.theme = theme ?? "light";
        if (surface) {
            this.root.style.setProperty("--rt-surface", surface);
        }
    }

    #setEditable(value) {
        this.editable = value;
        this.root.classList.toggle("rt-editing", value);
        this.text.contentEditable = value ? "true" : "false";
        this.text.setAttribute("aria-readonly", String(!value));
        this.title.readOnly = !value;
        this.#closeMenu();
        this.#draw();
        this.#fitTitle();
        this.#showState();
        if (!value) {
            this.text.blur();
            this.title.blur();
        }
    }

    #draw() {
        this.drawing.draw(this.doc, this.editable);
        this.text.classList.toggle("rt-blank", model.survey(this.doc).leaves.length === 1 && this.doc.content[0].type === "paragraph" && !this.doc.content[0].content.length);
        this.#showThreads();
        this.#askForImages();
    }

    // Images

    // Each image is asked for once. One that then fails to arrive is asked for again, since
    // its address works only for a while, but not for ever.
    #askForImages() {
        const ids = model.imagesIn(this.doc).filter(id => !this.asked.has(id));
        if (ids.length) {
            ids.forEach(id => this.asked.add(id));
            this.post({ type: "images", ids });
        }
    }

    // A picture that is showing keeps the address it came from: a newer address for the
    // same file would only fetch it again.
    #showImages(known) {
        for (const { id, state, url } of known) {
            const key = typeof id === "string" ? id.toLowerCase() : null;
            if (key && !(state === "ready" && this.images.get(key)?.state === "ready")) {
                this.images.set(key, { state, url: state === "ready" && /^https?:\/\//i.test(url ?? "") ? url : null });
            }
        }
        this.drawing.showImages();
    }

    #pictureFailed(id) {
        const tries = (this.failed.get(id) ?? 0) + 1;
        this.failed.set(id, tries);
        this.images.set(id, { state: tries > IMAGE_RETRIES ? "missing" : "loading" });
        this.drawing.showImages();
        if (tries <= IMAGE_RETRIES) {
            this.post({ type: "images", ids: [id] });
        }
    }

    // What is loaded anew is asked about anew, but a picture that is showing stays.
    #forgetImages() {
        this.asked.clear();
        this.failed.clear();
        for (const [id, known] of this.images) {
            if (known.state === "ready") {
                this.asked.add(id);
            } else {
                this.images.delete(id);
            }
        }
    }

    #showThreads() {
        for (const made of this.text.querySelectorAll("[data-thread]")) {
            made.classList.toggle("rt-settled", this.openThreads !== null && !this.openThreads.has(made.dataset.thread));
        }
    }

    #addLine() {
        const line = model.paragraph();
        this.doc.content.push(line);
        return line;
    }

    #fitTitle() {
        this.title.style.height = "auto";
        this.title.style.height = `${this.title.scrollHeight}px`;
    }

    // What the app is told

    #content() {
        return { title: this.title.value, body: model.write(this.doc) };
    }

    #changed() {
        clearTimeout(this.waiting);
        this.hasTyped = true;
        this.waiting = setTimeout(() => this.#flush(), CHANGED_AFTER);
    }

    #flush() {
        if (this.waiting !== null) {
            clearTimeout(this.waiting);
            this.waiting = null;
            this.post({ type: "changed", ...this.#content() });
        }
    }

    #read(id) {
        clearTimeout(this.waiting);
        this.waiting = null;
        this.post({ type: "read", id, ...this.#content(), typed: this.hasTyped });
    }

    // Changes and their history

    #run(change, kind = "command") {
        if (!this.editable) {
            return false;
        }
        this.#rememberPlace();
        const sel = change(this.doc, this.sel);
        if (!sel) {
            return false;
        }
        this.typed = null;
        this.sel = sel;
        this.#draw();
        this.#placeSelection();
        this.#record(kind);
        this.#changed();
        this.#showState();
        return true;
    }

    #snapshot() {
        return { doc: JSON.stringify(this.doc), ...this.#place() };
    }

    #place() {
        const { blocks } = model.survey(this.doc);
        const place = end => [blocks.indexOf(end.block), end.offset];
        return { anchor: place(this.sel.anchor), head: place(this.sel.head) };
    }

    // Called before a change, so that undoing it brings back what was selected for it.
    #rememberPlace() {
        const last = this.history.at(-1);
        if (last && !this.composedFrom) {
            Object.assign(last, this.#place());
        }
    }

    // Typing without a pause is undone as one.
    #record(kind) {
        const now = Date.now();
        const goesOn = kind === "typing" && this.lastKind === "typing" && now - this.lastAt < TYPING_PAUSE && this.history.length > 1;
        if (goesOn) {
            this.history.pop();
        }
        this.history.push(this.#snapshot());
        this.redone.length = 0;
        this.lastKind = kind;
        this.lastAt = now;

        let size = this.history.reduce((sum, entry) => sum + entry.doc.length, 0);
        while (this.history.length > 2 && (this.history.length > HISTORY_LENGTH || size > HISTORY_CHARACTERS)) {
            size -= this.history.shift().doc.length;
        }
    }

    #undo() {
        if (this.history.length > 1) {
            this.redone.push(this.history.pop());
            this.#restore(this.history.at(-1));
        }
    }

    #redo() {
        const next = this.redone.pop();
        if (next) {
            this.history.push(next);
            this.#restore(next);
        }
    }

    #restore(entry) {
        this.doc = JSON.parse(entry.doc);
        const { blocks } = model.survey(this.doc);
        const place = ([index, offset]) => {
            const block = blocks[Math.max(index, 0)] ?? this.#addLine();
            return { block, offset };
        };
        this.sel = { anchor: place(entry.anchor), head: place(entry.head) };
        this.lastKind = null;
        this.#draw();
        this.#placeSelection();
        this.#changed();
        this.#showState();
    }

    // The selection, on the page and in the document

    #readSelection() {
        const chosen = document.getSelection();
        if (!chosen?.anchorNode || !this.text.contains(chosen.anchorNode) || !this.text.contains(chosen.focusNode)) {
            return false;
        }
        const anchor = this.drawing.toModel(chosen.anchorNode, chosen.anchorOffset);
        const head = this.drawing.toModel(chosen.focusNode, chosen.focusOffset);
        if (!anchor || !head) {
            return false;
        }
        this.sel = { anchor, head };
        return true;
    }

    #placeSelection() {
        if (document.activeElement !== this.text) {
            this.text.focus({ preventScroll: true });
        }
        const [a, ao] = this.drawing.toPage(this.sel.anchor);
        const [h, ho] = this.drawing.toPage(this.sel.head);
        document.getSelection().setBaseAndExtent(a, ao, h, ho);
        this.#showCaret();
    }

    #showCaret() {
        const made = this.drawing.elements.get(this.sel.head.block);
        const [node, offset] = this.drawing.toPage(this.sel.head);
        const range = document.createRange();
        range.setStart(node, offset);
        const at = range.getClientRects()[0] ?? made.getBoundingClientRect();
        const view = this.scroller.getBoundingClientRect();
        const bottom = Math.min(view.bottom, window.visualViewport ? window.visualViewport.offsetTop + window.visualViewport.height : view.bottom);
        if (at.bottom > bottom - 24) {
            this.scroller.scrollTop += at.bottom - bottom + 48;
        } else if (at.top < view.top + 8) {
            this.scroller.scrollTop -= view.top - at.top + 24;
        }
    }

    #focusText() {
        if (this.editable) {
            this.#placeSelection();
        }
    }

    // Input

    #listen() {
        const on = (target, name, handler, options) => target.addEventListener(name, handler, options);

        on(document, "selectionchange", () => {
            if (!this.#readSelection()) {
                return;
            }
            if (this.typed && (!model.isCollapsed(this.sel) || this.sel.head.block !== this.typed.block || this.sel.head.offset !== this.typed.offset)) {
                this.typed = null;
            }
            this.#showState();
        });

        on(this.text, "beforeinput", e => this.#beforeInput(e));
        on(this.text, "input", e => this.#afterInput(e));
        on(this.text, "keydown", e => this.#keyDown(e));
        on(this.text, "compositionstart", () => this.#compositionStart());
        on(this.text, "compositionend", () => this.#compositionEnd());
        on(this.text, "copy", e => this.#copy(e));
        on(this.text, "cut", e => {
            if (this.#copy(e)) {
                this.#run(model.removeRange);
            }
        });
        on(this.text, "paste", e => this.#paste(e));
        on(this.text, "dragstart", e => e.preventDefault());
        on(this.text, "drop", e => e.preventDefault());
        on(this.text, "click", e => this.#click(e));
        on(this.text, "mousedown", e => {
            if (e.target.closest(".rt-check")) {
                e.preventDefault();
            }
        });

        // Below the last line there is always room for another.
        on(this.page, "mousedown", e => {
            if (this.editable && (e.target === this.page || e.target === this.text) && e.clientY > this.text.lastElementChild?.getBoundingClientRect().bottom) {
                e.preventDefault();
                this.#goToEnd();
            }
        });

        on(this.title, "input", () => {
            this.title.value = this.title.value.replace(/[\r\n]+/g, " ");
            this.#fitTitle();
            this.#changed();
        });
        on(this.title, "keydown", e => {
            if (e.key === "Enter" && !e.isComposing) {
                e.preventDefault();
                this.sel = model.caret(model.survey(this.doc).blocks[0] ?? this.#addLine());
                this.#focusText();
            } else if (this.#isSave(e)) {
                e.preventDefault();
                this.post({ type: "save" });
            }
        });
        on(window, "resize", () => this.#fitTitle());

        on(this.bar, "mousedown", e => {
            if (!e.target.closest("input")) {
                e.preventDefault();
            }
        });
        on(document, "pointerdown", e => {
            if (this.menu && !this.menu.contains(e.target) && !this.menuButton.contains(e.target)) {
                this.#closeMenu();
            }
        }, true);
        on(this.root, "keydown", e => {
            if (e.key === "Escape" && this.menu) {
                e.preventDefault();
                this.#closeMenu();
                this.#focusText();
            }
        });

        // The app around the editor listens to the page too, and must not take these as its own.
        for (const name of ["keydown", "keyup", "pointerdown", "pointermove", "pointerup", "pointercancel", "wheel", "beforeinput",
            "compositionstart", "compositionupdate", "compositionend", "contextmenu", "dragover", "dragenter", "dragleave", "drop", "paste"]) {
            on(this.root, name, e => e.stopPropagation(), { passive: true });
        }
    }

    #goToEnd() {
        const last = this.doc.content.at(-1);
        if (last.type !== "paragraph") {
            this.#run(doc => {
                const line = model.paragraph();
                doc.content.push(line);
                return model.caret(line);
            });
            return;
        }
        this.sel = model.caret(last, model.sizeOfBlock(last));
        this.#placeSelection();
    }

    #crossesBlocks() {
        return this.sel.anchor.block !== this.sel.head.block;
    }

    #beforeInput(e) {
        this.#readSelection();
        this.#rememberPlace();
        const { block, offset } = this.sel.head;
        const collapsed = model.isCollapsed(this.sel);
        const instead = change => {
            e.preventDefault();
            if (change) {
                this.#run(change);
            }
        };

        switch (e.inputType) {
            case "insertText":
                return this.#insertText(e, block, offset, collapsed);
            case "insertCompositionText":
            case "insertFromComposition":
            case "deleteCompositionText":
            case "insertReplacementText":
            case "insertTranspose":
                return;
            case "insertParagraph":
                return instead(model.splitBlock);
            case "insertLineBreak":
                return instead(model.insertBreak);
            case "historyUndo":
                e.preventDefault();
                return this.#undo();
            case "historyRedo":
                e.preventDefault();
                return this.#redo();
            case "formatBold":
                return instead(this.#toggle("bold"));
            case "formatItalic":
                return instead(this.#toggle("italic"));
            case "formatUnderline":
                return instead(this.#toggle("underline"));
            case "formatStrikeThrough":
                return instead(this.#toggle("strike"));
        }

        if (!e.inputType.startsWith("delete")) {
            e.preventDefault();
            return;
        }
        if (!collapsed) {
            instead(model.removeRange);
        } else if (/Forward$/.test(e.inputType) ? offset === model.sizeOfBlock(block) : offset === 0) {
            instead(/Forward$/.test(e.inputType) ? model.joinForward : model.joinBackward);
        }
    }

    #insertText(e, block, offset, collapsed) {
        if (e.isComposing || !e.data) {
            return;
        }
        if (e.data === " " && collapsed && this.#run(model.shapeFromTyping)) {
            e.preventDefault();
            return;
        }
        const inherits = JSON.stringify(model.marksAt(block, offset));
        const marks = this.typed?.marks ?? model.marksForTyping(block, offset);
        if (this.#crossesBlocks() || collapsed && JSON.stringify(marks) !== inherits) {
            e.preventDefault();
            this.#run((doc, sel) => model.insertText(doc, sel, e.data, marks), "typing");
        }
    }

    #afterInput(e) {
        const chosen = document.getSelection();
        const block = chosen?.focusNode ? this.drawing.blockAt(chosen.focusNode) : null;
        const drawn = this.text.querySelectorAll("p,h1,h2,h3,h4,h5,h6,pre").length;
        if (block && drawn === this.drawing.blocks.size && this.drawing.elements.get(block).isConnected) {
            this.drawing.readText(block);
            this.#readSelection();
        } else {
            // The browser did more than change the text of one block.
            this.doc = readDrawn(this.text);
            this.sel = model.caret(model.survey(this.doc).blocks[0]);
            this.#draw();
            this.#placeSelection();
        }
        this.text.classList.toggle("rt-blank", this.drawing.blocks.size === 1 && block?.type === "paragraph" && !block.content.length && this.doc.content[0] === block);
        if (!e.isComposing) {
            this.#record("typing");
        }
        this.#changed();
        this.#showState();
    }

    #compositionStart() {
        this.#readSelection();
        if (this.#crossesBlocks()) {
            this.#run(model.removeRange);
        }
        this.composedFrom = { ...model.ordered(this.doc, this.sel).from };
        this.composedMarks = this.typed?.marks ?? null;
    }

    #compositionEnd() {
        const { composedFrom: from, composedMarks: marks } = this;
        this.composedFrom = this.composedMarks = null;
        if (!this.#readSelection()) {
            return;
        }
        if (marks && this.sel.head.block === from?.block && this.sel.head.offset > from.offset) {
            const end = { ...this.sel.head };
            this.#run(doc => {
                const range = { anchor: from, head: end };
                for (const { type } of model.activeMarks(doc, range)) {
                    model.clearMark(doc, range, type);
                }
                marks.forEach(mark => model.setMark(doc, range, mark.type, mark.attrs));
                return model.caret(end.block, end.offset);
            }, "typing");
            return;
        }
        this.#record("typing");
    }

    #isSave = e => (isApple ? e.metaKey : e.ctrlKey) && !e.altKey && e.key.toLowerCase() === "s";

    #keyDown(e) {
        if (e.isComposing || !this.editable) {
            return;
        }
        this.#readSelection();
        const command = (isApple ? e.metaKey : e.ctrlKey) && !e.altKey;
        const key = e.key.toLowerCase();
        const shortcuts = {
            b: () => this.#apply(this.#toggle("bold")), i: () => this.#apply(this.#toggle("italic")), u: () => this.#apply(this.#toggle("underline")),
            e: () => this.#apply(this.#toggle("code")), k: () => this.#openLink(), y: () => this.#redo(),
            z: () => e.shiftKey ? this.#redo() : this.#undo(), s: () => this.post({ type: "save" }),
        };

        if (command && shortcuts[key] && (!e.shiftKey || key === "z")) {
            e.preventDefault();
            shortcuts[key]();
        } else if (command && e.shiftKey && (key === "x" || e.code === "Digit7" || e.code === "Digit8" || e.code === "Digit9")) {
            e.preventDefault();
            this.#apply(key === "x" ? this.#toggle("strike") : (doc, sel) => model.toggleList(doc, sel, { Digit7: "orderedList", Digit8: "bulletList", Digit9: "taskList" }[e.code]));
        } else if (e.key === "Tab" && !command) {
            const move = (doc, sel) => model.listType(doc, sel) ? (e.shiftKey ? model.outdent : model.indent)(doc, sel) : model.nextCell(doc, sel, e.shiftKey);
            if (model.listType(this.doc, this.sel) || model.tableAt(this.doc, this.sel)) {
                e.preventDefault();
                this.#run(move);
            }
        }
    }

    #copy(e) {
        this.#readSelection();
        if (model.isCollapsed(this.sel)) {
            return false;
        }
        e.preventDefault();
        const holder = document.createElement("div");
        holder.append(document.getSelection().getRangeAt(0).cloneContents());
        holder.querySelectorAll("button").forEach(button => button.remove());

        // An image is copied as the id of its file, not as an address that works for a while.
        holder.querySelectorAll("[data-image]").forEach(frame => frame.replaceChildren());
        e.clipboardData.setData("text/html", holder.innerHTML);
        e.clipboardData.setData("text/plain", document.getSelection().toString());
        return this.editable;
    }

    #paste(e) {
        e.preventDefault();
        if (!this.editable) {
            return;
        }
        this.#readSelection();
        const html = e.clipboardData.getData("text/html");
        const text = e.clipboardData.getData("text/plain").replace(/\r\n?/g, "\n");

        // An address pasted over text links it.
        const address = /^https?:\/\/\S+$/.test(text.trim()) ? model.readAddress(text) : null;
        if (address && !model.isCollapsed(this.sel) && !this.#crossesBlocks()) {
            this.#run((doc, sel) => model.setMark(doc, sel, "link", model.linkAttributes(address)));
            return;
        }

        const own = new Set(model.imagesIn(this.doc));
        const isOwnImage = id => own.has(id) || this.asked.has(id) && this.images.get(id)?.state !== "missing";
        const blocks = html && this.sel.head.block.type !== "codeBlock" ? readPasted(html, isOwnImage) : [];
        this.#run((doc, sel) => {
            if (blocks.length) {
                return model.insertBlocks(doc, sel, model.read({ type: "doc", content: blocks }).content);
            }
            if (sel.head.block.type === "codeBlock" || !text.includes("\n")) {
                return model.insertText(doc, sel, text, model.marksForTyping(sel.head.block, sel.head.offset));
            }
            return model.insertBlocks(doc, sel, text.split(/\n{1,2}/).map(line => model.paragraph(line ? [{ type: "text", text: line }] : [])));
        });
    }

    #click(e) {
        const check = e.target.closest(".rt-check");
        if (check) {
            const block = this.drawing.blockAt(check.parentNode.querySelector("p,h1,h2,h3,h4,h5,h6,pre"));
            if (this.editable && block) {
                const hadFocus = document.activeElement === this.text;
                this.#toggleTask(block, hadFocus);
            }
            return;
        }

        const link = e.target.closest("a");
        if (link) {
            e.preventDefault();
            if (link.getAttribute("href") && (!this.editable || (isApple ? e.metaKey : e.ctrlKey))) {
                this.post({ type: "link", href: link.getAttribute("href") });
            }
            return;
        }

        const passage = e.target.closest("[data-thread]:not(.rt-settled)");
        if (passage) {
            this.post({ type: "thread", threadId: passage.dataset.thread });
        }
    }

    // Ticking a task leaves the caret, and a phone's keyboard, as they were.
    #toggleTask(block, hadFocus) {
        if (!model.toggleTask(this.doc, block)) {
            return;
        }
        this.#draw();
        if (hadFocus) {
            this.#placeSelection();
        }
        this.#record("command");
        this.#changed();
    }

    // Commands

    // A mark asked for with nothing chosen is for what is typed next.
    #toggle(type) {
        return (doc, sel) => {
            if (!model.isCollapsed(sel)) {
                return model.toggleMark(doc, sel, type);
            }
            const marks = this.typed?.marks ?? model.marksForTyping(sel.head.block, sel.head.offset);
            this.#typeWith(marks.some(m => m.type === type) ? marks.filter(m => m.type !== type) : model.withMark(marks, type));
            return null;
        };
    }

    #colour(type, name) {
        return (doc, sel) => {
            if (!model.isCollapsed(sel)) {
                return name ? model.setMark(doc, sel, type, { color: name }) : model.clearMark(doc, sel, type);
            }
            const marks = (this.typed?.marks ?? model.marksForTyping(sel.head.block, sel.head.offset)).filter(m => m.type !== type);
            this.#typeWith(name ? model.withMark(marks, type, { color: name }) : marks);
            return null;
        };
    }

    #typeWith(marks) {
        if (this.sel.head.block.type !== "codeBlock") {
            this.typed = { block: this.sel.head.block, offset: this.sel.head.offset, marks };
        }
    }

    #apply(change) {
        this.#closeMenu();
        if (!this.#run(change) && this.editable) {
            this.#placeSelection();
            this.#showState();
        }
    }

    #setLink(href) {
        this.#apply((doc, sel) => {
            const attributes = model.linkAttributes(href);
            const there = model.linkAround(sel);
            if (there && model.isCollapsed(sel)) {
                model.setMark(doc, there.sel, "link", attributes);
                return sel;
            }
            return model.isCollapsed(sel)
                ? model.insertText(doc, sel, href.replace(/^(https?:\/\/|mailto:)/, ""), model.withMark(model.marksForTyping(sel.head.block, sel.head.offset), "link", attributes))
                : model.setMark(doc, sel, "link", attributes);
        });
    }

    // Where there is more than one place to choose an image from, the person says which.
    #askForImage(button) {
        const ask = from => {
            this.#closeMenu();
            this.post({ type: "image", from });
        };
        if (this.imageSources.length === 1) {
            ask(this.imageSources[0]);
            return;
        }
        const labels = { photos: this.words.imageFromPhotos, files: this.words.imageFromFiles };
        this.#openMenu(button, this.imageSources.map(source => this.#item(labels[source], () => ask(source))));
    }

    // Comments on a passage

    #askToComment() {
        if (model.isCollapsed(this.sel)) {
            return;
        }
        this.passage = this.sel;
        this.post({ type: "comment", quote: model.selectedText(this.doc, this.sel).slice(0, 2000) });
    }

    #markPassage(threadId) {
        const passage = this.passage;
        this.passage = null;
        const { blocks } = model.survey(this.doc);
        if (passage && blocks.includes(passage.anchor.block) && blocks.includes(passage.head.block)) {
            this.openThreads?.add(threadId);
            this.#run(doc => model.setMark(doc, passage, "comment", { threadId }));
        }
    }

    #unmarkPassage(threadId) {
        if (!model.hasComment(this.doc, threadId)) {
            return;
        }
        this.#run((doc, sel) => {
            for (const block of model.survey(doc).blocks) {
                block.content = block.content.map(node => {
                    const marks = node.marks?.filter(m => m.type !== "comment" || m.attrs.threadId !== threadId);
                    const { marks: _, ...rest } = node;
                    return marks?.length ? { ...rest, marks } : rest;
                });
            }
            return sel;
        });
    }

    #reveal(threadId) {
        const passage = [...this.text.querySelectorAll("[data-thread]")].find(made => made.dataset.thread === threadId);
        if (!passage) {
            return;
        }
        passage.scrollIntoView({ block: "center" });
        passage.classList.add("rt-revealed");
        setTimeout(() => passage.classList.remove("rt-revealed"), 1600);
    }

    // The bar and its menus

    #buildBar() {
        const { words } = this;
        this.buttons = [];
        this.bar.setAttribute("aria-label", words.formatting);

        const button = (label, face, press, state = {}) => {
            const made = make("button", "rt-button", face);
            made.type = "button";
            made.title = label;
            made.setAttribute("aria-label", label);
            made.addEventListener("click", () => press(made));
            this.buttons.push({ made, ...state });
            return made;
        };
        const letter = (text, className) => make("span", `rt-letter ${className}`, text);
        const mark = (type, label, face) => button(label, face, () => this.#apply(this.#toggle(type)), { isOn: s => s.marks.has(type) });
        const list = (type, label, name) => button(label, icon(name), () => this.#apply((doc, sel) => model.toggleList(doc, sel, type)), { isOn: s => s.list === type });
        const apart = () => make("span", "rt-apart");

        this.styleName = make("span", "rt-style");
        const style = button(words.style, make("span", "rt-choice", this.styleName, icon("down")), made => this.#styleMenu(made));
        const colour = button(words.colour, make("span", "rt-letter rt-colour", "A"), made => this.#colourMenu(made), { isOn: s => s.marks.has("textStyle") || s.marks.has("highlight") });

        this.bar.replaceChildren(
            style, apart(),
            mark("bold", words.bold, letter("B", "rt-b")), mark("italic", words.italic, letter("I", "rt-i")),
            mark("underline", words.underline, letter("U", "rt-u")), mark("strike", words.strike, letter("S", "rt-s")),
            colour, button(words.more, make("span", "rt-choice", letter("x²", ""), icon("down")), made => this.#moreMenu(made), { isOn: s => s.marks.has("code") || s.marks.has("subscript") || s.marks.has("superscript") }),
            apart(),
            list("bulletList", words.bullets, "bullets"), list("orderedList", words.numbers, "numbers"), list("taskList", words.tasks, "tasks"),
            button(words.outdent, icon("outdent"), () => this.#apply(model.outdent), { isOff: s => !s.list }),
            button(words.indent, icon("indent"), () => this.#apply(model.indent), { isOff: s => !s.list }),
            apart(),
            button(words.link, icon("link"), made => this.#openLink(made), { isOn: s => s.marks.has("link"), isLink: true }),
            button(words.table, icon("table"), made => this.#tableMenu(made), { isOn: s => s.inTable }),
            button(words.rule, icon("rule"), () => this.#apply(model.insertRule)),
            ...(this.imageSources.length ? [button(words.image, icon("image"), made => this.#askForImage(made))] : []),
            ...(this.canComment ? [button(words.comment, icon("comment"), () => this.#askToComment(), { isOff: s => s.collapsed })] : []),
            apart(),
            button(words.undo, icon("undo"), () => this.#undo(), { isOff: () => this.history.length < 2 }),
            button(words.redo, icon("redo"), () => this.#redo(), { isOff: () => !this.redone.length }));
    }

    #showState() {
        if (!this.editable || this.stateDue) {
            return;
        }
        this.stateDue = requestAnimationFrame(() => {
            this.stateDue = null;
            const marks = this.typed?.marks ?? model.activeMarks(this.doc, this.sel);
            const state = {
                marks: new Set(marks.map(m => m.type)), list: model.listType(this.doc, this.sel),
                inTable: model.around(this.doc, this.sel, model.isCell), collapsed: model.isCollapsed(this.sel),
            };
            const block = model.blockType(this.doc, this.sel);
            const quoted = block === "paragraph" && model.around(this.doc, this.sel, n => n.type === "blockquote");
            this.styleName.textContent = { heading1: this.words.heading1, heading2: this.words.heading2, heading3: this.words.heading3, codeBlock: this.words.code }[block]
                ?? (quoted ? this.words.quote : this.words.text);
            for (const { made, isOn, isOff } of this.buttons) {
                if (isOn) {
                    made.setAttribute("aria-pressed", String(isOn(state)));
                }
                if (isOff) {
                    made.disabled = isOff(state);
                }
            }
        });
    }

    #openMenu(button, content) {
        const again = this.menuButton === button;
        this.#closeMenu();
        if (again) {
            return false;
        }
        this.menuButton = button;
        this.menu = make("div", "rt-menu", ...content);
        this.menu.addEventListener("mousedown", e => {
            if (!e.target.closest("input")) {
                e.preventDefault();
            }
        });
        button.setAttribute("aria-expanded", "true");
        this.root.append(this.menu);
        const bounds = this.root.getBoundingClientRect();
        const at = button.getBoundingClientRect();
        const left = Math.max(8, Math.min(at.left - bounds.left, bounds.width - this.menu.offsetWidth - 8));
        this.menu.style.left = `${left}px`;
        this.menu.style.top = `${at.bottom - bounds.top + 4}px`;
        this.menu.style.maxHeight = `${bounds.height - (at.bottom - bounds.top) - 12}px`;
        return true;
    }

    #closeMenu() {
        this.menu?.remove();
        this.menuButton?.removeAttribute("aria-expanded");
        this.menu = this.menuButton = null;
    }

    #item(label, press, { className = "", isOn = false, isOff = false } = {}) {
        const made = make("button", `rt-item ${className}`, label);
        made.type = "button";
        made.disabled = isOff;
        if (isOn) {
            made.setAttribute("aria-current", "true");
        }
        made.addEventListener("click", press);
        return made;
    }

    #styleMenu(button) {
        const { words } = this;
        const now = model.blockType(this.doc, this.sel);
        const quoted = model.around(this.doc, this.sel, n => n.type === "blockquote");
        const set = (type, level) => () => this.#apply((doc, sel) => {
            const name = level ? `${type}${level}` : type;
            return name === model.blockType(doc, sel) ? sel : model.setBlock(doc, sel, type, { level });
        });
        this.#openMenu(button, [
            this.#item(words.text, set("paragraph"), { isOn: now === "paragraph" && !quoted }),
            ...[1, 2, 3].map(level => this.#item(words[`heading${level}`], set("heading", level), { className: `rt-as-h${level}`, isOn: now === `heading${level}` })),
            this.#item(words.quote, () => this.#apply(model.toggleQuote), { className: "rt-as-quote", isOn: quoted }),
            this.#item(words.code, set("codeBlock"), { className: "rt-as-code", isOn: now === "codeBlock" }),
        ]);
    }

    #moreMenu(button) {
        const { words } = this;
        const marks = new Set((this.typed?.marks ?? model.activeMarks(this.doc, this.sel)).map(m => m.type));
        const toggle = (type, label) => this.#item(label, () => this.#apply(this.#toggle(type)), { isOn: marks.has(type) });
        this.#openMenu(button, [
            toggle("code", words.inlineCode), toggle("subscript", words.subscript), toggle("superscript", words.superscript),
            this.#item(words.clear, () => {
                this.#typeWith([]);
                this.#apply((doc, sel) => model.isCollapsed(sel) ? null : model.clearFormatting(doc, sel));
            }),
        ]);
    }

    #colourMenu(button) {
        const { words } = this;
        const marks = this.typed?.marks ?? model.activeMarks(this.doc, this.sel);
        const row = (type, label) => {
            const now = marks.find(m => m.type === type)?.attrs?.color ?? null;
            const swatch = name => {
                const made = make("button", `rt-swatch rt-${type === "highlight" ? "fill" : "ink"}`, name ? (type === "highlight" ? "" : "A") : "");
                made.type = "button";
                made.title = name ? words[name] : words.none;
                made.setAttribute("aria-label", `${label}: ${made.title}`);
                made.setAttribute("aria-pressed", String(now === name));
                made.dataset.colour = name ?? "none";
                made.addEventListener("click", () => this.#apply(this.#colour(type, name)));
                return made;
            };
            return [make("div", "rt-label", label), make("div", "rt-swatches", ...[null, ...COLOURS].map(swatch))];
        };
        this.#openMenu(button, [...row("textStyle", words.textColour), ...row("highlight", words.highlight)]);
    }

    #tableMenu(button) {
        const { words } = this;
        const at = model.tableAt(this.doc, this.sel);
        if (!at) {
            this.#openMenu(button, [this.#item(words.insertTable, () => this.#apply((doc, sel) => model.insertTable(doc, sel)))]);
            return;
        }
        const change = (name, options) => this.#item(words[name], () => this.#apply((doc, sel) => model.changeTable(doc, sel, name)), { isOff: !at.isPlain && name !== "removeTable", ...options });
        this.#openMenu(button, [
            ...["rowAbove", "rowBelow", "columnBefore", "columnAfter"].map(name => change(name)),
            change("header", { isOn: at.hasHeader }),
            ...["removeRow", "removeColumn", "removeTable"].map(name => change(name, { className: "rt-danger" })),
        ]);
    }

    #openLink(button = this.buttons.find(b => b.isLink).made) {
        const { words } = this;
        const there = model.linkAround(this.sel);
        const field = make("input", "rt-field");
        field.type = "url";
        field.inputMode = "url";
        field.autocapitalize = "off";
        field.spellcheck = false;
        field.placeholder = words.linkAddress;
        field.setAttribute("aria-label", words.linkAddress);
        field.value = there?.href.replace(/^mailto:/, "") ?? "";
        const problem = make("div", "rt-problem");
        problem.setAttribute("role", "alert");
        const apply = () => {
            const href = model.readAddress(field.value);
            if (href) {
                this.#setLink(href);
            } else {
                problem.textContent = words.linkInvalid;
            }
        };
        field.addEventListener("keydown", e => {
            if (e.key === "Enter") {
                e.preventDefault();
                apply();
            }
        });
        const opened = this.#openMenu(button, [
            make("div", "rt-link", field, this.#item(words.apply, apply, { className: "rt-main" })), problem,
            ...(there ? [this.#item(words.removeLink, () => this.#apply((doc, sel) => {
                model.clearMark(doc, model.isCollapsed(sel) ? there.sel : sel, "link");
                return sel;
            }), { className: "rt-danger" })] : []),
        ]);
        if (opened) {
            field.focus();
            field.select();
        }
    }
}

export function attach(host, post) {
    const editor = new Editor(host, post);
    post({ type: "ready" });
    return message => editor.receive(message);
}
