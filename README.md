# Just a PDF Reader

A fast-startup, lightweight native Windows PDF reader built with C# / .NET 8 WPF, `Windows.Data.Pdf`, and `PdfPig` — **~0.25s cold start**, full Chinese (CJK) rendering, text search & selection, page screenshots, and zero bloat.

## Download

- **[Download `just-a-pdf-reader.exe` — Latest Release (Windows 10/11 x64)](https://github.com/fungsworkshop/just-a-pdf-reader/releases/latest/download/just-a-pdf-reader.exe)** — native single-file executable, requires [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) ([view all releases](https://github.com/fungsworkshop/just-a-pdf-reader/releases)).

### Quick Start
1. Launch `just-a-pdf-reader.exe` — no installer required.
2. Open a PDF via **Open** (`Ctrl+O`), drag-and-drop any `.pdf` onto the window, or pass a file path on the command line.
3. *(Optional)* Double-click `register_default_pdf.bat` next to `just-a-pdf-reader.exe` to register **Just a PDF Reader** in Windows Default Apps and set it as your default `.pdf` viewer.

## Features

### Why Just a PDF Reader?
Built natively for Windows on WPF and Windows' built-in `Windows.Data.Pdf` DirectWrite engine — no Chromium/Electron runtime, no cloud accounts, no upsell popups, and no background updater services.

- **Instant Startup & Low CPU / RAM Footprint**
  - Opens in **~0.25 seconds** using native `Windows.Data.Pdf` DirectWrite rendering with full **Simplified & Traditional Chinese (CJK)** support out of the box.
  - Direct **WinAPI** integration (`advapi32`, `kernel32`, `user32`, `dwmapi`) for Registry preferences, per-monitor DPI, clipboard text copy, native dark title bar, EcoQoS efficiency mode when minimized, and automatic working-set trimming.
  - Tightly bounded (24 MB / 6-page) LRU page cache with a single PDF engine instance per active tab, aggressive off-screen page & thumbnail bitmap eviction, idle working-set trimming, lightweight `DrawingContext` overlays, O(log N) scroll tracking, and low-RAM Workstation GC.

- **Multi-Tab Reading (Memory-Safe)**
  - Open multiple PDFs in tabs via **Open** (`Ctrl+O` / `Ctrl+T`), multi-file drag-and-drop, or passing multiple file paths on the command line.
  - Inactive tabs automatically release their rendered bitmaps, thumbnails, `PdfDocument` handles, and lazy text indexes — keeping only tiny metadata (scroll offset, zoom, rotation, layout, highlights, search query) and reloading seamlessly on switch.
  - Middle-click or `×` to close a tab, right-click for **Close Tab**, **Close Other Tabs**, or **Close All Tabs**, and duplicate-open detection switches directly to the existing tab.

- **Lazy On-Demand Text Search, Selection & Highlighting**
  - Text extraction (`PdfPig`) is completely lazy-loaded only when you interact with page text or press **Find** (`Ctrl+F`) — keeping pure reading overhead at zero.
  - Per-page on-demand text indexing with compact structs powers instant I-beam cursor text & table selection (double-click word, triple-click line, `Alt`+drag table column) with `Ctrl+C` copy.
  - Clickable **PDF link annotations** and **plain-text URLs** (`http://`, `https://`, `www.`, `mailto:`): hover for hand cursor + URL preview tooltip, click to open in your default browser, or right-click to **Open Link in Browser** / **Copy Link Address** (dragging still selects text normally).
  - Right-click page menu: **Copy**, **Highlight Selection**, **Remove / Clear Highlights**, **Copy Whole Page Screenshot**, **Save Whole Page Screenshot (PNG)**, and **Save Whole File Screenshots** (exports every page as separate PNGs to a folder).

- **Flexible Reading & Page Layouts**
  - Four page layouts: **Continuous Scroll**, **Single Page**, **Two-Page Facing**, and **Book Cover Spread** (with mouse-wheel page turning in Single & Two-Page modes).
  - **Zoom (`25%–400%`)**, preset menu, centered `Ctrl` + Mouse Wheel zoom, **Auto Fit Width (`Ctrl+0`)**, **Auto Fit Page (`Ctrl+9`)**, and **90° Rotation** (`R` / `Shift+R`).
  - Collapsible left **Thumbnail Sidebar** (`Ctrl+B`) that builds lazily only when open and frees bitmaps when closed, direct **Jump to Page** (`Ctrl+G`), and **Light / Dark Theme** toggle with native Windows dark titlebar.
  - Responsive toolbar that automatically wraps cleanly into two rows below `960px` width.

- **Password-Protected PDFs & Streaming Native Printing**
  - Lightweight raw-trailer encryption probe and themed password unlock dialog with reveal toggle and full text search/copy after unlock.
  - Streaming Windows **Print Dialog** (`Ctrl+P`) rendering one page at a time (all pages, current page, or custom page ranges) to keep print memory low.
  - Auto-saved preferences (zoom/fit mode, page layout, theme, sidebar state) stored via WinAPI in Windows Registry (`HKCU\Software\JustAPDFReader`), with zero network traffic.

## Keyboard Shortcuts

| Shortcut | Action |
|---|---|
| `Ctrl+O` / `Ctrl+T` | Open PDF(s) in New Tab |
| `Ctrl+W` | Close Active Tab |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | Next / Previous Tab |
| `Ctrl+F` | Focus Find bar (`Enter` / `Shift+Enter` for Next/Prev, `Esc` to clear) |
| `Ctrl+P` | Print PDF |
| `Ctrl+B` | Toggle Thumbnail Sidebar |
| `Ctrl+G` | Jump to Page |
| `Ctrl++` / `Ctrl+-` | Zoom In / Zoom Out (`Ctrl` + Mouse Wheel also zooms) |
| `Ctrl+0` / `Ctrl+9` | Auto Fit Width / Auto Fit Page |
| `R` / `Shift+R` | Rotate Clockwise / Counter-Clockwise 90° |
| `Ctrl+C` | Copy selected text |
| `PageUp` / `PageDown` | Previous / Next Page (`Left` / `Right` in non-continuous layouts) |
| `Home` / `End` | Jump to First / Last Page |

## Uninstallation
Just a PDF Reader is a portable executable and does not install background services. To uninstall:
1. Close the app and delete `just-a-pdf-reader.exe`.
2. *(Optional)* Delete saved settings and file-association registry keys under `HKCU\Software\JustAPDFReader`, `HKCU\Software\Classes\JustAPDFReader.Document`, and `HKCU\Software\Classes\Applications\just-a-pdf-reader.exe`.

## Building from Source (For Developers)

### On Windows 10 / 11 (One-Click)
```bat
build_exe.bat
```
If the .NET 8 SDK is not installed, `build_exe.bat` automatically installs `Microsoft.DotNet.SDK.8` via `winget`, restores `PdfPig`, and publishes `dist\just-a-pdf-reader.exe`.

### Using the .NET CLI
```powershell
# Framework-dependent single-file build (fast, compact; requires .NET 8 Desktop Runtime)
dotnet publish JustAPDFReader.csproj -c Release -r win-x64 -o dist

# Optional self-contained portable build (works on PCs without .NET 8 installed)
dotnet publish JustAPDFReader.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist-portable
```

## Code Signing Policy
See [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md) for release signing and privacy details.

## License
Licensed under the [MIT License](LICENSE).
