// Shows what the server pushes to this browser, and opens what a notice is about when it
// is clicked. bloop-client.js registers it with this folder as its scope, which holds no
// page of the app, so it takes no part in loading the site.
const openMessage = "bloop-push-open";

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
async function open(link) {
    const target = place(link);
    const windows = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
    const tab = windows.find(window => !window.url.startsWith(self.registration.scope));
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
