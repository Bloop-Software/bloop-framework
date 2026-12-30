// Browser plumbing for Bloop client apps, imported once by BrowserClient.InitialiseAsync.

// Secrets live in IndexedDB, encrypted with an AES key the browser keeps as
// non-extractable: a copy of the stored data cannot be opened anywhere else, and no
// script, this one included, can read the key out.
const databaseName = "bloop-client";
const storeName = "secrets";
const keyName = "key";

function openDatabase() {
    return new Promise((resolve, reject) => {
        const request = indexedDB.open(databaseName, 1);
        request.onupgradeneeded = () => request.result.createObjectStore(storeName);
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error);
    });
}

function inStore(database, mode, action) {
    return new Promise((resolve, reject) => {
        const transaction = database.transaction(storeName, mode);
        const request = action(transaction.objectStore(storeName));
        transaction.oncomplete = () => resolve(request ? request.result : undefined);
        transaction.onerror = () => reject(transaction.error);
        transaction.onabort = () => reject(transaction.error);
    });
}

async function withDatabase(action) {
    const database = await openDatabase();
    try {
        return await action(database);
    } finally {
        database.close();
    }
}

async function key(database) {
    const existing = await inStore(database, "readonly", store => store.get(keyName));
    if (existing) {
        return existing;
    }

    const created = await crypto.subtle.generateKey({ name: "AES-GCM", length: 256 }, false, ["encrypt", "decrypt"]);
    try {
        // add, not put: when two tabs create a key at once, the first one kept wins.
        await inStore(database, "readwrite", store => store.add(created, keyName));
        return created;
    } catch {
        return await inStore(database, "readonly", store => store.get(keyName));
    }
}

export function secretGet(name) {
    return withDatabase(async database => {
        const stored = await inStore(database, "readonly", store => store.get("value:" + name));
        if (!stored) {
            return null;
        }
        try {
            const plain = await crypto.subtle.decrypt({ name: "AES-GCM", iv: stored.iv }, await key(database), stored.data);
            return new TextDecoder().decode(plain);
        } catch {
            return null;
        }
    });
}

export function secretSet(name, value) {
    return withDatabase(async database => {
        const iv = crypto.getRandomValues(new Uint8Array(12));
        const data = await crypto.subtle.encrypt({ name: "AES-GCM", iv }, await key(database), new TextEncoder().encode(value));
        await inStore(database, "readwrite", store => store.put({ iv, data }, "value:" + name));
    });
}

export function secretRemove(name) {
    return withDatabase(database => inStore(database, "readwrite", store => store.delete("value:" + name)));
}

// One tab at a time holds a name, from when it first asks until it closes. A tab that was
// refused is asked about afresh each time, so it takes over once the holder has gone. A
// browser that cannot tell its tabs apart is taken as having one.
const holds = new Map();

export function holdTake(name) {
    if (!navigator.locks) {
        return Promise.resolve(true);
    }

    let hold = holds.get(name);
    if (!hold) {
        hold = new Promise(resolve => {
            navigator.locks.request(name, { ifAvailable: true }, lock => {
                if (!lock) {
                    holds.delete(name);
                    resolve(false);
                    return undefined;
                }

                resolve(true);
                return new Promise(() => { });
            }).catch(() => resolve(true));
        });
        holds.set(name, hold);
    }

    return hold;
}

// Copies of what the server answered, kept for viewing offline, encrypted as the secrets are.
const offlinePrefix = "offline:";

export function offlineGet(name) {
    return secretGet(offlinePrefix + name);
}

export function offlineSet(name, value) {
    return secretSet(offlinePrefix + name, value);
}

export function offlineClear() {
    return withDatabase(async database => {
        const keys = await inStore(database, "readonly", store => store.getAllKeys());
        await inStore(database, "readwrite", store => {
            for (const key of keys) {
                if (typeof key === "string" && key.startsWith("value:" + offlinePrefix)) {
                    store.delete(key);
                }
            }
            return null;
        });
    });
}

export function preferenceGet(name) {
    try {
        return localStorage.getItem(name);
    } catch {
        return null;
    }
}

export function preferenceSet(name, value) {
    localStorage.setItem(name, value);
}

export function preferenceRemove(name) {
    localStorage.removeItem(name);
}

export function origin() {
    return globalThis.location.origin;
}

export function deviceName() {
    const agent = navigator.userAgent;
    const browser =
        /Edg\//.test(agent) ? "Edge" :
        /Firefox\//.test(agent) ? "Firefox" :
        /Chrome\//.test(agent) ? "Chrome" :
        /Safari\//.test(agent) ? "Safari" : "Browser";
    const system =
        /iPhone/.test(agent) ? "iPhone" :
        /iPad/.test(agent) || (/Macintosh/.test(agent) && navigator.maxTouchPoints > 1) ? "iPad" :
        /Android/.test(agent) ? "Android" :
        /Mac OS X/.test(agent) ? "macOS" :
        /Windows/.test(agent) ? "Windows" :
        /Linux/.test(agent) ? "Linux" : null;
    return system ? `${browser} on ${system}` : browser;
}

// Sign-in runs in a window of its own. Browsers only let a page open a window straight
// from a click, so the window is opened blank first and given its address later. The
// sign-in pages send it back to signin-callback.html, which reports on a channel only
// pages of this origin can use, then closes.
const windowName = "bloop-sign-in";
const windowFeatures = "popup,width=520,height=720";
const channelName = "bloop-sign-in";
let signInWindow = null;
let channel = null;

export function openSignInWindow() {
    signInWindow = window.open("about:blank", windowName, windowFeatures);
    return signInWindow != null;
}

export function navigateSignInWindow(address) {
    if (signInWindow && !signInWindow.closed) {
        signInWindow.location.replace(address);
        return true;
    }
    signInWindow = window.open(address, windowName, windowFeatures);
    return signInWindow != null;
}

export function closeSignInWindow() {
    if (signInWindow && !signInWindow.closed) {
        signInWindow.close();
    }
    signInWindow = null;
}

export function listenForSignIn(received) {
    stopListeningForSignIn();
    channel = new BroadcastChannel(channelName);
    channel.onmessage = event => {
        if (event.data && typeof event.data.query === "string") {
            received(event.data.query);
        }
    };
}

export function stopListeningForSignIn() {
    if (channel) {
        channel.close();
        channel = null;
    }
}

// The build the site serves now, as its build.json names it. Empty when the site cannot be
// asked or names none. The file is beside the page, found from this script's own address
// because the page's address changes as the app moves around.
export async function latestBuild() {
    try {
        const response = await fetch(new URL("../../build.json", import.meta.url), { cache: "no-cache" });
        if (!response.ok) {
            return "";
        }
        const named = await response.json();
        return typeof named.build === "string" ? named.build : "";
    } catch {
        return "";
    }
}

export function reload() {
    globalThis.location.reload();
}

// A tab can come back into view without the window gaining focus, and the other way round.
export function whenShown(shown) {
    document.addEventListener("visibilitychange", () => {
        if (document.visibilityState === "visible") {
            shown();
        }
    });
    globalThis.addEventListener("focus", () => shown());
}

export function addressPath() {
    return globalThis.location.pathname;
}

// Changes the address the page shows without loading it again.
export function addressShow(path, replace) {
    if (replace) {
        history.replaceState(null, "", path);
    } else {
        history.pushState(null, "", path);
    }
}

// Back and forward move between the addresses addressShow gave the page.
export function addressListen(moved) {
    globalThis.addEventListener("popstate", () => moved(globalThis.location.pathname));
}
