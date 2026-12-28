# Gopage

Gopage is a lightweight .NET 9 Chromium automation CLI and MCP stdio server. The Core project uses the Chrome DevTools Protocol directly over `ClientWebSocket`; the CLI uses `System.CommandLine` and JSON source generation.

## Install

Download the zip for your platform from [Releases](https://github.com/karasungurhuseyinardil/GoPage/releases), extract it, then:

```powershell
.\Gopage.Cli.exe extension install   # registers the Gopage Bridge and prints the extension folder
```

Load that folder in `chrome://extensions` (Developer mode, **Load unpacked**). To use Gopage from an AI agent, register it as an MCP server, for example in Claude Code:

```powershell
claude mcp add gopage --scope user -e GOPAGE_ATTACH=auto '--' C:\path\to\Gopage.Cli.exe serve --mcp
```

## Build

```powershell
dotnet build Gopage.sln
dotnet publish Gopage.Cli/Gopage.Cli.csproj -c Release -r win-x64
```

Use a matching runtime identifier for macOS or Linux when publishing there.

Native AOT on Windows needs the Visual Studio "Desktop development with C++" workload. If publishing fails with `'vswhere.exe' is not recognized` followed by a `link.exe` error, the shell has `NoDefaultCurrentDirectoryInExePath` set (some tools and agent sandboxes set it); Visual Studio's `VsDevCmd.bat` then cannot run `vswhere.exe` from its own folder. Clear it for that shell (`Remove-Item Env:NoDefaultCurrentDirectoryInExePath`) and publish again.

## Commands

```text
gopage open <url> [--browser chrome|edge|brave] [--headless] [--profile <name>]
gopage screenshot <url> --out <path> [--selector <css>] [--full-page]
gopage capture <url> [--out-dir gopage-capture] [--selector <css>] [--max 10] [--min-size 40]
gopage snapshot <url> [--max-chars 20000]
gopage eval <url> --js <expression>
gopage tabs [--cdp-port <port>] [--cdp-url <url>]
gopage tabs close <tab-id>...
gopage whatsapp [--phone <number>] [--text <message>]
gopage whatsapp chats
gopage whatsapp connect --key-file <path> [--url http://127.0.0.1:3000] [--session default]
gopage whatsapp search <chat> [<words>] [--from yyyy-MM-dd] [--to yyyy-MM-dd] [--sender <name>] [--context 2] [--max 50]
gopage app open <name>|list [<filter>]|add <name> <path>|remove <name>
gopage anydesk <id or alias>
gopage serve --mcp
gopage extension install [--extension-id <id>]|status|uninstall|pack [--out <zip>]
```

`open` remains attached until the browser closes or Ctrl+C is pressed. Browser discovery accepts `GOPAGE_BROWSER_PATH` as an executable override. Without `--profile`, the process uses a temporary profile and removes it on exit; named profiles live under the user's `.gopage/profiles` directory.

`open`, `snapshot`, `eval`, and `screenshot` also accept `--attach`, `--cdp-port`, `--cdp-url`, `--tab-url`, `--tab-title`, `--tab-id`, and `--reuse-tab`. `--cdp-url` accepts HTTP(S) or WebSocket URLs. With no port or URL, Gopage checks standard Chrome, Edge, and Brave `DevToolsActivePort` files, then falls back to port 9222. When an explicit tab filter is used, eval and screenshot preserve that selected page; without a filter, their URL argument navigates the newly created or reused tab. Disconnecting an attached session closes only its CDP sockets.

## Using the browser that is already open

`gopage open <url>` and the MCP `browser_open` tool first try the user's running browser. They navigate its focused tab (or a new tab with `--new-tab` / `newTab: true`); when no running browser is reachable they launch a new one as before. Closing an attached session only detaches: the browser and its tabs stay open.

### Gopage Bridge extension (recommended, no remote debugging)

Gopage ships its own browser extension and native messaging host, so the browser never opens a debugging port:

```powershell
gopage extension install          # writes the extension, registers the host for the current user (Chrome, Edge, Brave, Chromium)
```

Then once per browser: open `chrome://extensions`, turn on Developer mode, click **Load unpacked** and pick the folder the command printed (`%LOCALAPPDATA%\Gopage\extension`). `gopage extension status` shows whether the bridge is connected; `gopage extension uninstall` removes the registration.

How it works: the browser starts Gopage as a native messaging host for the extension (fixed ID `bhmcogofifignjdkapbmhnkagbbebgkg`, the only allowed origin). The host listens on a named pipe restricted to the current OS user; Gopage clients connect to that pipe. The extension drives tabs with `chrome.tabs` and `chrome.debugger`, and the browser shows its "started debugging this browser" bar while a session is attached. Pressing Cancel on that bar ends the session; tabs of a Gopage process that exits are detached automatically. `install` copies the running build into `%LOCALAPPDATA%\Gopage\host\<version>` so the build output is never locked; run it again after updating Gopage: a connected extension reloads itself with the new files.

Store copies of the extension (Chrome Web Store, Edge Add-ons) get their own extension ID. The IDs of the published listings are built into Gopage; for any other copy run `gopage extension install --extension-id <id>` (the ID is shown on the extensions page). `gopage extension pack` writes the zip to upload to a store, see [docs/store-listing.md](docs/store-listing.md). Privacy: [PRIVACY.md](PRIVACY.md).

Limits: browser pages (`chrome://`, the Web Store) cannot be automated; `data:` URLs are rendered into `about:blank`; `file:` URLs need "Allow access to file URLs" on the extension.

#### Incognito tabs

Browsers keep extensions out of incognito windows until you allow it: open `chrome://extensions`, choose **Details** on Gopage Bridge and turn on **Allow in Incognito** (**Allow in InPrivate** in Edge). `gopage extension status` shows whether it is on. While it is on, Gopage, and agents using it, can see your open incognito tabs.

- Open a page: `gopage open <url> --incognito`, or `browser_open` with `incognito: true`. It always opens a new tab, in the incognito window that is already open or in a new one. All open incognito windows share their sign-ins; close them all first for a clean start.
- Use an open incognito tab: `browser_list_tabs` marks them with `incognito: true` (`[incognito]` in `gopage tabs`); pass the `tabId`, `tabUrl` or `tabTitle` to `browser_attach`. Add `incognito: true` to consider only incognito tabs, and `reuseTab: true` for the one in front.

Without `incognito`, opening pages and reusing the focused tab stay in regular windows.

### Remote debugging (optional)

If a browser exposes remote debugging (`chrome://inspect/#remote-debugging` or `--remote-debugging-port=9222 --user-data-dir=<folder>`), Gopage uses it when the extension is not connected. It reads the `DevToolsActivePort` file and works whether or not the browser serves the `/json` HTTP endpoints.

Control the behaviour with `--launch` on the CLI, `attach: "auto" | "never" | "always"` on `browser_open`, or the `GOPAGE_ATTACH` environment variable (`auto` by default). Headless requests and `--profile` always launch. When the extension is connected but an operation fails, the error is reported instead of launching a new browser.

The MCP server speaks newline-delimited JSON-RPC on stdin/stdout and exposes `browser_open`, `browser_attach`, `browser_list_tabs`, `browser_close_tabs`, `browser_show`, `browser_navigate`, `browser_eval`, `browser_snapshot`, `browser_click`, `browser_drag`, `browser_hover`, `browser_scroll`, `browser_type`, `browser_press_key`, `browser_wait_for`, `browser_screenshot`, `browser_capture_elements`, `browser_close`, `app_open`, `app_list`, `anydesk_connect`, `whatsapp_open`, `whatsapp_list_chats`, and `whatsapp_search`.

Every tool that works on a page reports its full address, after redirects, so you can see where the agent is and open the page yourself. For `browser_eval` and the other tools it is a separate `Page: <address>` block after the result. The address opens a fresh copy of the page; ask the agent for `browser_show` to bring the very tab it is working in to the front.

### Reading and using a page

`browser_snapshot` returns the visible page as compact text: title and URL, headings, text, and every link, button, field, checkbox and select with a reference such as `[e12]`, its label, and its state (value, checked, expanded, disabled). Hidden elements are left out; long pages are cut at `maxChars` (20000 by default) and the snapshot says so. `gopage snapshot <url>` prints the same from the CLI.

The references feed the interaction tools. Each tool also accepts a CSS selector instead of a reference, or `text=<visible text>` for elements without one, such as table rows (`text=17:00`). When several elements have that text, nothing is clicked and the error lists a reference for each.

- `browser_click` scrolls the element into view and clicks its centre with real mouse events (`doubleClick: true` for a double click). When another element covers it, the tool clicks it through script instead and says so. `button: "right"` right-clicks: the page's own context menu opens and shows up in the next snapshot, while the browser's menu stays closed. `at` picks another point: `start` or `end` of the element's text, or `x,y` in pixels from its top left corner.
- `browser_drag` presses the left button on `from`, moves to `to` (the same element when omitted) and releases. `fromAt` and `toAt` take the same points as `at`. It selects text and returns it (`fromAt: "start"`, `toAt: "end"` for all the text of an element), moves sliders, draws on a canvas, and drags and drops, including HTML `draggable` elements. The user's own mouse pointer is not moved.
- `modifiers` on `browser_click` holds `ctrl`, `shift`, `alt` or `meta` during the click, for example to select several rows.
- `browser_hover` leaves the mouse over an element, which opens hover menus and tooltips.
- `browser_scroll` turns the wheel over an element (`down` and `right` in pixels, negative for up and left), so tables with their own scroll bar move and load more rows. It reports what moved and how far it can still go. While the page is hidden behind another window or tab, it is scrolled through script instead, and the result says so.
- `browser_type` focuses a field, replaces its text (or appends with `clear: false`), and presses Enter with `submit: true`. It works for inputs, text areas and editable content.
- `browser_press_key` presses Enter, Tab, Escape, Backspace, Delete, Space, the arrow keys, Home, End, PageUp, PageDown, or one character.
- `browser_wait_for` waits until an element matching `selector` or the text `text` appears, or disappears with `gone: true` (`timeoutMs`, 10 seconds by default). It keeps waiting through page loads.

`browser_close` ends a session and leaves the tab open in your browser. `browser_close_tabs` closes tabs by the IDs from `browser_list_tabs` and reports each one; an unknown ID closes nothing, and a page that asks about unsaved changes stays open.

References are reset by every snapshot and lost when the page changes; take a new snapshot then.

### Screenshots

`browser_screenshot` returns the PNG as MCP image content, so the agent sees it. It captures the viewport by default, one element with `selector`, or the whole page with `fullPage: true`, and also writes the file when `path` is given. `browser_capture_elements` finds the visible images, tables, charts (`canvas`, `svg`), figures, videos and iframes on the page (or the elements matching `selector`), skips ones smaller than `minSize` pixels and ones nested in another match, scrolls each into view so lazy images load, and returns one cropped PNG per element with its tag, size, position, label (alt text, caption or aria-label) and source. `gopage capture` does the same from the CLI and saves `element-<n>-<tag>.png` files.

How screenshots are taken and what to expect:

- Areas larger than the window (a long table, the full page) are captured in window-sized tiles that are scrolled into view one by one and stitched together. This works even when the browser window is in the background, where Chromium's own beyond-the-viewport capture never answers. Fixed and sticky parts such as site headers are hidden on every tile after the first so they do not repeat, and images are stitched at the screen's scaling (125 %, 150 %...), so they come out sharp.
- One image is at most 16000 pixels on each side. A longer page is cut there, and the tool says so and how much is missing.
- Models accept images of at most 8000 pixels per side and a few MB. Larger screenshots are shrunk by a whole factor for the MCP response, and the full-resolution PNG is written to the given `path`, or to `%TEMP%\gopage\screenshots` (copies older than a day are removed). For readable detail use `selector` or `browser_capture_elements` rather than `fullPage`.
- Capturing scrolls the page and loads lazy images; afterwards the scroll position and the images' lazy loading are put back.
- Every browser command times out after 60 seconds with an error instead of waiting forever (for example when the window is minimized).

### Desktop apps (Windows)

`app_open` and `gopage app open` open an app by its Start menu name. Register anything that is not in the Start menu, such as a portable program, once: `gopage app add anydesk "C:\Tools\AnyDesk.exe"`. Agents can only open apps by name: they cannot register apps or pass a path or arguments. Gopage starts the app but does not control its window.

`anydesk_connect` and `gopage anydesk <id or alias>` open AnyDesk (installed, or registered as `anydesk`) and request a connection. The other side has to accept; if a password is needed, type it in AnyDesk. Gopage never takes it.

### WhatsApp

`whatsapp_open` and `gopage whatsapp` open the WhatsApp desktop app (Windows and macOS) through its `whatsapp:` link. `phone` (with country code) opens that chat and `text` prefills a message; nothing is sent until you press Send. Gopage does not read or control the app.

`whatsapp_search` and `gopage whatsapp search` find messages without opening WhatsApp, in chats you exported yourself and in live messages from a SafeWA gateway.

**Exported chats.** On the phone, open the chat, choose *Export chat* without media, and save the `.txt` or `.zip` in `.gopage/whatsapp` in your user folder; only that folder is read. The file name is the chat name. Then ask your agent, for example, "find what was said about permissions in the Qlik group", or run `gopage whatsapp search Qlik "yetki|access"`. `|` separates alternatives, words match inside longer words, and case and accents are ignored.

An export is a snapshot: export again to include newer messages.

**Live messages.** Run SafeWA on the same computer and connect once: `gopage whatsapp connect --key-file <SafeWA folder>\data\.read-api-key.txt`. That key can only list chats and read messages. Gopage stores the path of the key file, not the key, and only talks to addresses on this computer. SafeWA has to be running; when it is not, or WhatsApp is disconnected, the result says so. When a chat has both, the export fills in the time before the first live message.

The search runs on your computer, but when an agent runs it, the messages it returns go to that agent's model provider.

## License

MIT, see [LICENSE](LICENSE).
