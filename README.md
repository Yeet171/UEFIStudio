# UEFI Studio

A Windows editor for UEFI firmware images (AMI Aptio-style BIOS ROMs):
browse and edit the HII/IFR setup forms, swap and recolor the embedded
images, transplant CPU microcode - then rebuild the ROM with the
factory's exact compression. C# / WinForms (.NET 10), dark mode, plus a
headless CLI for everything the GUI does.

> **Flash at your own risk.** UEFI Studio rewrites your BIOS image; a
> bad write can leave the board unbootable, and recovery depends on what
> the board offers (BIOS Flashback, dual BIOS, or a hardware programmer).
> The validation suite checks the ROM bytes the tool parses and rebuilds
> - it cannot check the physical flash itself. The only boards I have
> actually flashed and boot-validated so far: ASRock Z97 Extreme4,
> ASRock Z890 Taichi OCF, ASUS ROG Crosshair X670E Gene.

## Screenshots

![Form Browser](docs/form-browser.png)

*Form Browser over an ASRock Z890 board's BIOS - the form navigation
tree, the question grid (type / access / failsafe / optimal / Suppress
If / range), and the suppression conditions of the selected question in
the panel below.*

![Customization window](docs/customization-hub.png)

*Customization window - 515 image slots inventoried from the ROM, each
with a thumbnail. Slot 116 (a 1920x1080 boot-logo JPEG) has a demo
replacement loaded: smaller images are padded and larger ones
re-compressed to fit the slot's factory size budget, so no ROM address
ever moves.*

![Customization window - recoloring](docs/customization-hub-recolor.png)

*Recolor sliders in the same window - HSV shift of the selected image
with a live before/after preview and gray protection.*

## Features

- **Form Browser** - the whole setup tree (hundreds of forms, thousands
  of questions), global search, suppression toggles, Ref jumps, and
  suppression readability: hover a *Suppress If* cell to see what the
  condition is conditioned on, or open the full "Why suppressed?"
  report.
- **HII editor** - field-level edits with a session edit queue, undo,
  and prompt/help string renaming.
- **Customization window** - *Images*: inventory and swap every embedded
  image slot from a list with thumbnails, across the slot models found
  in the wild (ASRock nested sections, ASUS packed stores and loose
  containers, Gigabyte raw records and freeform records, MSI image
  banks). *Recolor*: per-image HSV shift with live preview, in the same
  window.
- **One Save ROM button** - writes every queued edit (forms, strings,
  images, microcode) into one image; partial exports sit in the Export
  menu.
- **Microcode swap** - splice newer/covering CPU microcode containers
  in from another BIOS, with a chipset-era check.
- **AGESA swap** *(experimental)* - on AM4/AM5 images, list the AMD
  PSP/BIOS directories and take the low 16 MB region from another ROM.
- **Byte-exact ROM rebuild** - a factory-exact LZMA1 optimal encoder
  (no-edit saves reproduce vendor-compressed sections byte-for-byte)
  and a gap-mode rebuilder that keeps every other address untouched.
  Verified on a 97-board sweep (589 checks, 0 failures; every no-edit
  save byte-identical to factory).
- **Headless CLI** - `--romsave`, `--imglist`, `--imgswap`,
  `--ucodeswap`, `--agesalist`, `--ocreport`, `--suppwhy`, `--rename`,
  and more.

## Building & running

Requires the .NET 10 SDK:

```
dotnet build -c Release
```

Run `bin\Release\net10.0-windows\UEFIStudio.exe` with a BIOS ROM as its
argument (or launch it without arguments and open one via Ctrl+O).
`dotnet publish -c Release -r win-x64 --self-contained false` produces
a ~1.3 MB framework-dependent package. The native LZMA accelerator
(`native/lzma7zenc`) is optional - the app falls back to the managed
encoder if the DLL is missing.

## License

MIT - see [LICENSE.txt](LICENSE.txt). The Form Browser / HII-editor UX
is inspired by [boringboredom/UEFI-Editor](https://github.com/boringboredom/UEFI-Editor);
no code is copied from it. Bundled-component notices live in
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).