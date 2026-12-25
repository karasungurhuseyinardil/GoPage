// Gopage Bridge: relays commands from the local Gopage process (via native messaging) to chrome.tabs and chrome.debugger.
// The native host is only reachable by processes of the same OS user through a named pipe; no TCP port is opened.
const HOST = "com.gopage.bridge";
const PROTOCOL = "1.3";
const attached = new Set();
let port = null;
let retryMs = 1000;
let retryTimer = null;

function setBadge(connected) {
  chrome.action.setBadgeText({ text: connected ? "" : "off" }).catch(() => {});
  chrome.action.setTitle({ title: connected ? "Gopage Bridge: connected" : "Gopage Bridge: native host not connected (run 'gopage extension install')" }).catch(() => {});
}

function connect() {
  if (port) return;
  clearTimeout(retryTimer);
  try {
    port = chrome.runtime.connectNative(HOST);
  } catch (e) {
    port = null;
    scheduleReconnect();
    return;
  }
  port.onMessage.addListener(onHostMessage);
  port.onDisconnect.addListener(() => {
    const reason = chrome.runtime.lastError?.message ?? "disconnected";
    console.warn("Gopage host disconnected:", reason);
    port = null;
    setBadge(false);
    scheduleReconnect();
  });
  setBadge(true);
  retryMs = 1000;
}

function scheduleReconnect() {
  clearTimeout(retryTimer);
  retryTimer = setTimeout(connect, retryMs);
  retryMs = Math.min(retryMs * 2, 30000);
}

function post(message) {
  try { port?.postMessage(message); } catch (e) { console.warn("Gopage post failed:", e); }
}

async function onHostMessage(message) {
  const { id, method, params = {} } = message ?? {};
  if (id === undefined || typeof method !== "string") return;
  try {
    const result = await dispatch(method, params);
    post({ id, result: result ?? {} });
  } catch (e) {
    post({ id, error: String(e?.message ?? e) });
  }
}

function toTab(t) {
  return { id: t.id, windowId: t.windowId, active: !!t.active, incognito: !!t.incognito, title: t.title ?? "", url: t.url ?? t.pendingUrl ?? "", status: t.status ?? "" };
}

// The tab the user looked at last in a normal or an incognito window. The two are never mixed: a regular request must
// not touch a private tab, and a private one must not land in a regular window. Incognito tabs are only visible here
// when the user turned on "Allow in Incognito" for this extension.
async function activeTab(incognito = false) {
  const tabs = await chrome.tabs.query({ active: true, windowType: "normal" });
  const matching = tabs.filter((t) => t.incognito === incognito);
  try {
    const win = await chrome.windows.getLastFocused({ windowTypes: ["normal"] });
    const focused = matching.find((t) => t.windowId === win.id);
    if (focused) return focused;
  } catch {}
  return matching.sort((a, b) => (b.lastAccessed ?? 0) - (a.lastAccessed ?? 0))[0] ?? null;
}

async function ensureIncognitoAllowed() {
  if (!(await chrome.extension.isAllowedIncognitoAccess()))
    throw new Error("Incognito access is off. Turn on 'Allow in Incognito' ('Allow in InPrivate' in Edge) in the details of Gopage Bridge on the extensions page.");
}

async function createBlankTab(incognito, active) {
  const url = "about:blank";
  const near = await activeTab(incognito);
  if (near) return await chrome.tabs.create({ url, active, windowId: near.windowId });
  const win = await chrome.windows.create({ url, incognito, focused: active });
  const tab = win?.tabs?.[0];
  if (!tab || tab.incognito !== incognito) throw new Error(`The browser did not open ${incognito ? "an incognito" : "a normal"} window.`);
  return tab;
}

// Resolves when the navigation started by `start` has finished loading. A "complete" only counts after a "loading"
// seen since `start` ran, and never for about:blank unless that is the target: a freshly created tab still delivers
// the events of its own initial about:blank load, which must not be mistaken for the requested page.
function waitForComplete(tabId, timeoutMs, start, targetUrl) {
  const wantsBlank = (targetUrl ?? "") === "about:blank";
  return new Promise((resolve, reject) => {
    let done = false;
    let started = false;
    let sawLoading = false;
    const finish = (fn, value) => {
      if (done) return;
      done = true;
      clearTimeout(timer);
      chrome.tabs.onUpdated.removeListener(onUpdated);
      chrome.tabs.onRemoved.removeListener(onRemoved);
      fn(value);
    };
    const onUpdated = (id, info, tab) => {
      if (id !== tabId || !started) return;
      if (info.status === "loading") { sawLoading = true; return; }
      if (info.status !== "complete" || !sawLoading) return;
      if (!wantsBlank && (tab.url ?? "") === "about:blank") return;
      finish(resolve, tab);
    };
    const onRemoved = (id) => { if (id === tabId) finish(reject, new Error("The tab was closed while loading.")); };
    const timer = setTimeout(() => finish(reject, new Error(`Timed out after ${timeoutMs} ms waiting for the tab to load.`)), timeoutMs);
    chrome.tabs.onUpdated.addListener(onUpdated);
    chrome.tabs.onRemoved.addListener(onRemoved);
    Promise.resolve().then(() => { started = true; return start(); }).catch((e) => finish(reject, e));
  });
}

async function ensureUrlAllowed(url) {
  if (typeof url === "string" && url.toLowerCase().startsWith("file:") && !(await chrome.extension.isAllowedFileSchemeAccess()))
    throw new Error("Opening file: URLs needs 'Allow access to file URLs' turned on for Gopage Bridge on the extensions page.");
}

async function dispatch(method, p) {
  switch (method) {
    case "ping":
      return { version: chrome.runtime.getManifest().version, userAgent: navigator.userAgent, incognitoAccess: await chrome.extension.isAllowedIncognitoAccess() };
    case "extension.reload":
      // Unpacked extensions re-read their files from disk; the bridge reconnects and starts the newly registered host.
      setTimeout(() => chrome.runtime.reload(), 100);
      return {};
    case "tabs.list":
      return { tabs: (await chrome.tabs.query({})).map(toTab) };
    case "tabs.active": {
      if (p.incognito) await ensureIncognitoAllowed();
      const tab = await activeTab(!!p.incognito);
      return { tab: tab ? toTab(tab) : null };
    }
    case "tabs.create": {
      const url = p.url || "about:blank";
      await ensureUrlAllowed(url);
      if (p.incognito) await ensureIncognitoAllowed();
      const created = await createBlankTab(!!p.incognito, p.active !== false);
      if (url === "about:blank") return { tab: toTab(created) };
      const loaded = await waitForComplete(created.id, p.timeoutMs ?? 30000, () => chrome.tabs.update(created.id, { url }), url);
      return { tab: toTab(loaded ?? created) };
    }
    case "tabs.navigate": {
      await ensureUrlAllowed(p.url);
      const loaded = await waitForComplete(p.tabId, p.timeoutMs ?? 30000, () => chrome.tabs.update(p.tabId, { url: p.url }), p.url);
      return { tab: toTab(loaded) };
    }
    case "tabs.activate": {
      const tab = await chrome.tabs.update(p.tabId, { active: true });
      await chrome.windows.update(tab.windowId, { focused: true });
      return { tab: toTab(tab) };
    }
    case "debugger.attach":
      if (!attached.has(p.tabId)) {
        await chrome.debugger.attach({ tabId: p.tabId }, PROTOCOL);
        attached.add(p.tabId);
      }
      return {};
    case "debugger.detach":
      if (attached.has(p.tabId)) {
        attached.delete(p.tabId);
        await chrome.debugger.detach({ tabId: p.tabId }).catch(() => {});
      }
      return {};
    case "cdp":
      if (!attached.has(p.tabId)) throw new Error("Debugger is not attached to this tab.");
      return await chrome.debugger.sendCommand({ tabId: p.tabId }, p.method, p.params ?? {});
    default:
      throw new Error(`Unknown bridge method '${method}'.`);
  }
}

chrome.debugger.onDetach.addListener((source, reason) => {
  if (source.tabId === undefined) return;
  attached.delete(source.tabId);
  post({ event: "detached", tabId: source.tabId, reason });
});

// Native messaging keeps the service worker alive while the port is open; the alarm revives it if it was stopped.
chrome.alarms.create("gopage-keepalive", { periodInMinutes: 1 });
chrome.alarms.onAlarm.addListener(() => connect());
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
connect();
