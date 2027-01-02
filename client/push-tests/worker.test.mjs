import { test } from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import vm from "node:vm";

// What the worker made is of its own realm, which a strict comparison would tell apart.
const plain = value => JSON.parse(JSON.stringify(value));

const source = await readFile(new URL("../Bloop.Client.Browser/wwwroot/push-worker.js", import.meta.url), "utf8");
const origin = "https://my.example.test";
const scope = origin + "/_content/Bloop.Client.Browser/";

// A browser as the worker sees it: the tabs that are open, and what it was asked to do.
// Subscription is what the push service holds for this browser, and keptKey the server
// key the page left for the worker.
function browser(tabs = [], { subscription = null, keptKey = null, refuses = false } = {}) {
    const handlers = {};
    const shown = [];
    const opened = [];
    const subscribed = [];
    const windows = tabs.map(url => ({
        url,
        focused: false,
        messages: [],
        async focus() {
            this.focused = true;
            return this;
        },
        postMessage(message) {
            this.messages.push(message);
        },
    }));
    const self = {
        location: new URL(scope + "push-worker.js"),
        registration: {
            scope,
            async showNotification(title, options) {
                shown.push({ title, ...options });
            },
            pushManager: {
                async getSubscription() {
                    return subscription;
                },
                async subscribe(options) {
                    if (refuses) {
                        throw new Error("Not allowed");
                    }
                    subscribed.push({ ...options, applicationServerKey: Array.from(options.applicationServerKey) });
                    subscription = { endpoint: "https://push.example.test/new" };
                    return subscription;
                },
            },
        },
        caches: {
            async open(name) {
                return {
                    async match(address) {
                        return name === "bloop-push" && String(address) === scope + "push-key" && keptKey != null
                            ? { text: async () => keptKey }
                            : undefined;
                    },
                };
            },
        },
        clients: {
            async matchAll() {
                return windows;
            },
            async openWindow(url) {
                opened.push(url);
            },
        },
        addEventListener(name, handler) {
            handlers[name] = handler;
        },
        skipWaiting() { },
    };
    vm.runInNewContext(source, { self, URL, atob });

    async function raise(name, event) {
        let waited;
        handlers[name]({ ...event, waitUntil: promise => { waited = promise; } });
        await waited;
    }

    return {
        get shown() {
            return plain(shown);
        },
        opened,
        windows,
        get subscribed() {
            return plain(subscribed);
        },
        replaced: newSubscription => raise("pushsubscriptionchange", { newSubscription }),
        messages: index => plain(windows[index].messages),
        push: text => raise("push", { data: text == null ? null : { json: () => JSON.parse(text), text: () => text } }),
        click: link => raise("notificationclick", { notification: { close() { }, data: { link } } }),
    };
}

test("a push is shown with its title and body, and keeps its link for the click", async () => {
    const b = browser();
    await b.push(JSON.stringify({ title: "Website", body: "Ada assigned you “Draft the brief”", link: origin + "/open/acme/WEB-12" }));
    assert.deepEqual(b.shown, [{ title: "Website", body: "Ada assigned you “Draft the brief”", data: { link: origin + "/open/acme/WEB-12" } }]);
});

test("a push that is not the server's JSON is still shown, under the site's name", async () => {
    const b = browser();
    await b.push("Something happened");
    await b.push(null);
    await b.push(JSON.stringify({ title: 7, body: ["x"] }));
    assert.deepEqual(b.shown, [
        { title: "my.example.test", body: "Something happened", data: { link: "" } },
        { title: "my.example.test", body: "", data: { link: "" } },
        { title: "my.example.test", body: "", data: { link: "" } },
    ]);
});

test("clicked with the app open, its tab comes forward and is told where to go", async () => {
    const b = browser([scope + "signin-callback.html", origin + "/plan"]);
    await b.click(origin + "/open/acme/WEB-12");
    assert.deepEqual(b.opened, []);
    assert.equal(b.windows[0].focused, false);
    assert.equal(b.windows[1].focused, true);
    assert.deepEqual(b.messages(1), [{ type: "bloop-push-open", link: origin + "/open/acme/WEB-12" }]);
});

test("clicked with the app open and no link, its tab only comes forward", async () => {
    const b = browser([origin + "/plan"]);
    await b.click("");
    assert.equal(b.windows[0].focused, true);
    assert.deepEqual(b.messages(0), []);
});

test("clicked with no tab of the app open, the link is opened", async () => {
    const b = browser([scope + "signin-callback.html"]);
    await b.click(origin + "/open/acme/document/0b0e6f0a-5a4b-4c8e-9d55-3f0d2a1b7c11");
    await b.click("");
    assert.deepEqual(b.opened, [origin + "/open/acme/document/0b0e6f0a-5a4b-4c8e-9d55-3f0d2a1b7c11", origin + "/"]);
});

test("a link to anywhere but this site opens the site itself", async () => {
    const b = browser();
    await b.click("https://elsewhere.example/open/acme/WEB-12");
    await b.click("javascript:alert(1)");
    await b.click("/open/acme/WEB-12");
    assert.deepEqual(b.opened, [origin + "/", origin + "/", origin + "/open/acme/WEB-12"]);

    const open = browser([origin + "/plan"]);
    await open.click("https://elsewhere.example/open/acme/WEB-12");
    assert.equal(open.windows[0].focused, true);
    assert.deepEqual(open.messages(0), []);
});

test("a subscription the push service drops is made again with the key the page left", async () => {
    const b = browser([scope + "signin-callback.html", origin + "/plan"], { keptKey: "AQID-_8\n" });
    await b.replaced(null);
    assert.deepEqual(b.subscribed, [{ userVisibleOnly: true, applicationServerKey: [1, 2, 3, 251, 255] }]);
    assert.deepEqual(b.messages(0), []);
    assert.deepEqual(b.messages(1), [{ type: "bloop-push-changed" }]);
});

test("a subscription the browser already replaced is only told to the open app", async () => {
    const given = browser([origin + "/plan"], { keptKey: "AQID" });
    await given.replaced({ endpoint: "https://push.example.test/given" });
    assert.deepEqual(given.subscribed, []);
    assert.deepEqual(given.messages(0), [{ type: "bloop-push-changed" }]);

    const held = browser([origin + "/plan"], { keptKey: "AQID", subscription: { endpoint: "https://push.example.test/held" } });
    await held.replaced(null);
    assert.deepEqual(held.subscribed, []);
    assert.deepEqual(held.messages(0), [{ type: "bloop-push-changed" }]);
});

test("with notifications switched off, which leaves no key, nothing is subscribed or told", async () => {
    const b = browser([origin + "/plan"]);
    await b.replaced(null);
    assert.deepEqual(b.subscribed, []);
    assert.deepEqual(b.messages(0), []);
});

test("a push service that refuses leaves the worker standing and the app untold", async () => {
    const b = browser([origin + "/plan"], { keptKey: "AQID", refuses: true });
    await b.replaced(null);
    assert.deepEqual(b.subscribed, []);
    assert.deepEqual(b.messages(0), []);
    await b.push(JSON.stringify({ title: "Website", body: "Still here" }));
    assert.equal(b.shown.length, 1);
});
