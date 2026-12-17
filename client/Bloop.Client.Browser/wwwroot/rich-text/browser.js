// Hosts the editor in an element of the browser app, which passes it messages as JSON.
import { attach } from "./editor.js";

const editors = new WeakMap();
let styled;

// The site's own style sheet, added the first time an editor is shown.
function style() {
    styled ??= new Promise(resolve => {
        const link = document.createElement("link");
        link.rel = "stylesheet";
        link.href = new URL("editor.css", import.meta.url);
        link.onload = link.onerror = resolve;
        document.head.append(link);
    });
    return styled;
}

export async function start(element, post) {
    await style();
    editors.set(element, attach(element, message => {
        if (message.type === "link") {
            window.open(message.href, "_blank", "noopener,noreferrer");
        } else {
            post(JSON.stringify(message));
        }
    }));
}

// Says when the caret comes to the editor, for the app to take it from its own fields.
export function onFocus(element, focused) {
    element.addEventListener("focusin", () => focused());
}

export function send(element, message) {
    editors.get(element)?.(JSON.parse(message));
}
