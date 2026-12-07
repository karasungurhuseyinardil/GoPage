# Store listing: Gopage Bridge

Text and answers to paste into the Chrome Web Store developer dashboard and Microsoft Partner Center (Edge Add-ons).

## Package

```powershell
gopage extension pack --out gopage-bridge-extension.zip
```

The zip is also attached to every GitHub release. It is the embedded extension without the manifest `key` (stores reject it and assign their own ID).

## Name

Gopage Bridge

## Short description (max 132 characters)

Lets the Gopage CLI and AI agents automate your open browser tabs locally, without enabling remote debugging.

## Detailed description

Gopage Bridge connects your browser to Gopage, a lightweight open-source browser automation tool and MCP server (https://github.com/karasungurhuseyinardil/GoPage).

With the bridge, Gopage and AI agents that use it (Claude Code, Antigravity and other MCP clients) open pages in the browser you already use, in your focused tab or a new one, instead of starting a separate browser. You keep your sign-ins, and the browser never opens a remote debugging port.

How it works:
- Install Gopage and run `gopage extension install` once. It registers Gopage as this extension's native messaging host for your user account only.
- When Gopage or an agent opens a page, the extension drives the tab with the browser's debugger API. The browser shows its "started debugging this browser" bar during the session; press Cancel to stop it at any time.
- Everything stays on your computer. The extension has no analytics and sends nothing to any server.

Requires the Gopage program (Windows, macOS, Linux): https://github.com/karasungurhuseyinardil/GoPage/releases

## Category

Developer Tools

## Single purpose

Let the locally installed Gopage automation program control browser tabs at the user's request.

## Permission justifications

- **debugger**: Gopage automates pages through the Chrome DevTools Protocol (navigate, evaluate JavaScript, take screenshots). `chrome.debugger` is the only way an extension can send these commands. It is attached only to the tab Gopage is working in, only while a Gopage session is active, and the browser shows its debugging bar while it is.
- **tabs**: list open tabs, find the focused tab, open a new tab, switch to it and navigate it, as Gopage requests.
- **nativeMessaging**: the extension's only communication channel is the Gopage program on the same computer (host `com.gopage.bridge`), registered by the user with `gopage extension install`.
- **alarms**: a one-minute alarm restarts the native messaging connection if the service worker was stopped.
- **Remote code**: No. All code is in the package.

## Data usage

- Collects no user data. Check none of the data categories.
- Certify: data is not sold, not used for purposes unrelated to the single purpose, not used for creditworthiness.

## Privacy policy URL

https://github.com/karasungurhuseyinardil/GoPage/blob/main/PRIVACY.md

## Images to prepare

- Icon 128x128: `Gopage.Core/Extension/icons/icon128.png`
- At least one screenshot, 1280x800 or 640x400 (for example a page opened by an agent, with the debugging bar visible).
- Small promo tile 440x280 (optional on Chrome, recommended).

## After the listing is approved

1. Copy the store-assigned extension ID (Chrome Web Store and Edge Add-ons each assign one).
2. Add both to `ExtensionBridge.StoreExtensionIds` in `Gopage.Core/ExtensionBridge.cs` and release a new Gopage version, so `gopage extension install` registers them.
3. Until that release, users of the store copy run `gopage extension install --extension-id <store id>`.
