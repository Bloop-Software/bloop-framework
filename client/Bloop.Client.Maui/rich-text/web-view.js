// Hosts the editor in an app's web view, which passes it messages as JSON.
import { attach } from "./editor.js";

const receive = attach(document.body, message => window.HybridWebView.SendRawMessage(JSON.stringify(message)));
window.addEventListener("HybridWebViewMessageReceived", e => {
    const message = JSON.parse(e.detail.message);
    if (message.surface) {
        document.documentElement.style.backgroundColor = message.surface;
    }
    receive(message);
});

// A phone's keyboard covers part of the page without making it smaller. The editor keeps
// to the part that shows, so that its toolbar stays in sight and the caret above the keys.
const seen = window.visualViewport;

function fit() {
    document.body.style.top = `${seen.offsetTop}px`;
    document.body.style.height = `${seen.height}px`;
}

seen.addEventListener("scroll", fit);
seen.addEventListener("resize", () => {
    fit();
    receive({ type: "showCaret" });
});
