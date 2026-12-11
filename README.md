<img src="Assets/sitka.ico" align="left" width="64" style="margin-right:8px">
<br><br>

# Sitka

An e-book reader for Windows.

![Screenshot](screenshot.png)

## Features

- **Formats:** EPUB (2 and 3), Mobipocket / Kindle (MOBI, AZW, AZW3), FictionBook (FB2), CBZ / CBR (comic book archives), HTML, and PDF. Books protected by DRM can't be opened.
- **Library:** a grid of your books with covers, metadata, and reading progress. Search, and sort by title, author, recently opened, or progress. Your place is saved in every book and restored when you reopen it.
- **Reading:** paginated or scrolled layout, one page or two. Font family, size, and line spacing are adjustable, with light, sepia, dark, invert, and nord themes, and optional auto-hyphenation.
- **Fullscreen:** one button hides all the chrome so only the book shows; a floating button or Esc brings it back.
- **Navigation:** table of contents, a reading-progress slider that seeks, and keyboard shortcuts (arrow keys and Page Up / Page Down turn pages, Ctrl+F finds, Ctrl+O opens a book).
- **Find:** search the whole book, the current chapter, or the current page, with a match count and next / previous (F3 / Shift+F3).
- **Bookmarks and annotations:** bookmarks, highlights in five colours, and notes, stored per book.
- **Dictionary lookup:** select a word and look it up in an online dictionary or encyclopedia.
- **Text-to-speech:** the current chapter read aloud with Windows speech synthesis — play, pause, resume, stop.
- **Popup footnotes:** footnote links open inline instead of taking you away from the page.
- **Reading time:** an estimate of the time left in the book (and in the chapter) is shown while you read.
- **OPDS catalogs:** browse a catalog and download EPUBs straight into the library.

## Installation

### Run Time Requirements

- Windows 10 version 2004 (build 19041) or later, or Windows 11 (x64)

Sitka is self-contained, so there are no other run time dependencies.

### Download

Download `Sitka-Setup.exe` from the [Releases](https://github.com/AndrewKordula1/Sitka/releases) page and run it. The installer is per-user — no administrator rights are needed — and adds a Start menu shortcut. Uninstall from Add/Remove Programs; your library and settings are kept. The app is unsigned, so Windows SmartScreen will warn on first run, as it does for any unsigned app.

### Obtaining the Source

```
git clone https://github.com/AndrewKordula1/Sitka.git
```

Or download the source as a zip from the repository page.

### Building from Source

You will need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0); the Windows App SDK is restored from NuGet by the build. Then run:

```
build.bat
```

`build.bat` runs `dotnet build -c Release`, and the executable lands in `bin\Release\net10.0-windows10.0.19041.0\win-x64\Sitka.exe`. Run it with `run.bat`, or launch the exe directly.

To build the installer as well, install [Inno Setup 6](https://jrsoftware.org/isinfo.php) and run `make-installer.bat` (optionally with a version, e.g. `make-installer.bat 1.0.1`): it publishes the app self-contained and compiles `Sitka.iss` into `installer-output\Sitka-Setup.exe`. Pushing a `v*` tag does the same in GitHub Actions and attaches the installer to the release.

Settings, the library, bookmarks, and annotations are stored as plain JSON files under `%LOCALAPPDATA%\Sitka`.

## License

Sitka is licensed under the [Apache License 2.0](LICENSE).

The following JavaScript libraries are bundled in this software:

- [epub.js](https://github.com/futurepress/epub.js), which is licensed under the BSD 3-Clause license.
- [JSZip](https://stuk.github.io/jszip/), which is dual licensed under the MIT License and the GPLv3; it is used here under the MIT License.
- [PDF.js](https://mozilla.github.io/pdf.js/), which is licensed under the Apache License 2.0.
