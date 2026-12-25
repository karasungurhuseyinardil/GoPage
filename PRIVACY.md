# Gopage Bridge privacy policy

_Last updated: December 25, 2026_

Gopage Bridge is a browser extension that lets the Gopage program, running on your own computer, control tabs in your browser. This policy covers the extension and the Gopage native host it talks to.

## What data is collected

None. Gopage Bridge does not collect, store, sell or send personal data, browsing history, page contents or usage statistics to the developer or to any third party. It contains no analytics and no remote code.

## How the extension works with your data

- The extension talks only to the Gopage program on the same computer, through the browser's native messaging channel. Gopage then makes that channel available on a named pipe that only your own operating system account can open. No network port is opened.
- Gopage asks the extension to list tabs, open or switch tabs, navigate them and run Chrome DevTools Protocol commands (such as reading a page title, running a script or taking a screenshot). It does this only when you, or an AI agent you set up, run a Gopage command.
- The results of these commands (for example a screenshot or a page's text) go only to the Gopage process that asked for them, on your computer. What that program, or an AI agent using it, does with the results is under your control and is not part of this extension.
- Incognito (InPrivate) tabs are out of reach unless you turn on "Allow in Incognito" for the extension. While it is on, Gopage can list, open and control incognito tabs like other tabs; the extension stores nothing about them.
- While Gopage controls a tab, the browser shows its "started debugging this browser" bar. Pressing Cancel on that bar stops the session.

## Permissions

| Permission | Why it is needed |
|---|---|
| `debugger` | Run DevTools Protocol commands (navigate, evaluate, screenshot) in the tab Gopage controls. |
| `tabs` | List, open, focus and navigate tabs, and find the active tab. |
| `nativeMessaging` | Connect to the Gopage program installed on the same computer. |
| `alarms` | Reconnect to Gopage if the background service worker was stopped. |

## Contact

Questions or concerns: open an issue at https://github.com/karasungurhuseyinardil/GoPage/issues.
