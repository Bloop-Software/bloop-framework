// Shows what the server pushes to this browser, and opens what a notice is about when it
// is clicked. bloop-client.js registers it with this folder as its scope, which holds no
// page of the app, so it takes no part in loading the site.
const openMessage = "bloop-push-open";
const changedMessage = "bloop-push-changed";
const keyStore = "bloop-push";

self.addEventListener("install", () => self.skipWaiting());

// The server pushes { title, body, link }. Anything else is shown as it came.
function read(data) {
    if (!data) {
        return {};
    }
    try {
        const notice = data.json();
        return notice && typeof notice === "object" ? notice : { body: String(notice) };
    } catch {
        return { body: data.text() };
    }
}

function text(value) {
    return typeof value === "string" ? value : "";
}

// A push comes from outside the browser, so only an address of this site is opened.
// Null for any other, and for a notice that names none.
function place(link) {
    if (!link) {
        return null;
    }
    try {
        const address = new URL(link, self.location.origin);
        return address.origin === self.location.origin ? address.href : null;
    } catch {
        return null;
    }
}

self.addEventListener("push", event => {
    const notice = read(event.data);
    event.waitUntil(self.registration.showNotification(text(notice.title) || self.location.host, {
        body: text(notice.body),
        data: { link: text(notice.link) },
    }));
});

// A tab that already shows the site is brought forward and told where to go, which keeps
// what is open in it. Only without one is the site opened afresh. The pages beside this
// script, such as the one sign-in ends on, are not the app.
async function appTabs() {
    const windows = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
    return windows.filter(window => !window.url.startsWith(self.registration.scope));
}

async function open(link) {
    const target = place(link);
    const [tab] = await appTabs();
    if (!tab) {
        await self.clients.openWindow(target || self.location.origin + "/");
        return;
    }

    let shown = tab;
    try {
        shown = await tab.focus() || tab;
    } catch {
        // A browser may refuse to bring a tab forward. It is still told where to go.
    }
    if (target) {
        shown.postMessage({ type: openMessage, link: target });
    }
}

self.addEventListener("notificationclick", event => {
    event.notification.close();
    event.waitUntil(open(text(event.notification.data && event.notification.data.link)));
});

// The page leaves the server key it subscribed with here, and takes it away when the
// person switches notifications off.
async function serverKey() {
    const store = await self.caches.open(keyStore);
    const kept = await store.match(new URL("push-key", self.registration.scope));
    return kept ? (await kept.text()).trim() : "";
}

function keyBytes(key) {
    return Uint8Array.from(atob(key.replace(/-/g, "+").replace(/_/g, "/")), character => character.charCodeAt(0));
}

// A push service may replace a subscription at any time, and the old one is then dead.
// The worker cannot show the server whose browser this is, so it only subscribes again
// and tells any open tab of the app, which registers the new subscription. With no tab
// open the server learns of it the next time the app starts.
async function renew(replacement) {
    if (!replacement && !await self.registration.pushManager.getSubscription()) {
        const key = await serverKey();
        if (!key) {
            return;
        }
        await self.registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: keyBytes(key) });
    }

    for (const tab of await appTabs()) {
        tab.postMessage({ type: changedMessage });
    }
}

self.addEventListener("pushsubscriptionchange", event => {
    event.waitUntil(renew(event.newSubscription).catch(() => { }));
});
