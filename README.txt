UEFI Studio - UEFI firmware editor (GUI + headless CLI)
Framework-dependent win-x64 package (~1.3 MB): requires the .NET 10 Desktop
Runtime installed on the machine (the old self-contained bundle shipped the
whole 119 MB runtime instead). Built 2026-12-21 - size diet; equivalence vs
the self-contained build proven (UEFIStudio.dll byte-identical; 4-board
romsave/rename/suppwhy ladder + golden --browser blob all byte-identical,
diag/verifyb/smoke_size.sh). Feature baseline 2026-12-20: suppression
readability - what each SuppressIf is conditioned on (GUI + --suppwhy).

GUI:  UEFIStudio.exe          (no arguments opens the window)
      Open ROM Ctrl+O - edit HII forms / images (Ctrl+I) / Customize hub /
      microcode swap (Ctrl+M) - Save ROM Ctrl+R.
      Single-window flow: opening another ROM loads INTO the live editor.
      If the new ROM has no bindable HII tree (legacy-only dump, metadata-
      only Setup modules), a notice names the file + reason and the editor
      keeps its previous document; the FFS-tree window shows the walk.
      Suppression readability: the browser's "Suppress If" cell hovers into
      the readable condition ("when 'I2C Channel' is 'I2C0'"); double-click
      it for the toggle menu + "Why suppressed? - full report…" (condition,
      head shape, raw op-stream hex, every referenced question); the HII
      editor tree/field pane shows the same condition on [SuppressIf] ops.
      Edits are session-only (no persistence layer yet).

CLI (headless modes, first argument selects the mode):
      --romsave <rom> [--sec=0xOFF] [--k=N] [--out=dir]   rebuild ROM with edits
      --imglist <rom> [--sec=0xOFF] [--dumpdir=dir]       image-slot inventory
      --imgswap <rom> --sec=0xOFF --slot=N --image=f     single image swap
      --ucodelist <rom> [--dumpdir=dir] [--hint]          CPU microcode inventory
      --ucodeswap <romA> --from <romB> [--out=p] [--force]  swap microcode from another BIOS
      --selftest <rom> <outBin> [refBin] [--sec=0xOFF]   decode round-trip check
      --rename / --reproedit / --patchrom                 string rename, repro, patch
      --walk <rom> / --walkcmp <rom> <report.txt>         FFS walk / compare
      --guitree <rom>                                    deep HII scan diagnostic
                                                         (volumes, inner FVs, form/string
                                                         packages, per-region hit census)
      --tianopack <rom>                                   Tiano re-pack self-check
      --suppwhy <rom|ifr-blob> [--verbose]                readable suppression conditions:
                                                         renders what every SuppressIf is
                                                         conditioned on; gates = all rendered,
                                                         start cross-check, no unknown ops;
                                                         head/length/reference census
      --hii <blob> / --ifr / --browser / --dumpdec / --encrt
      --sec / --out / --k / --mt N / --engine             global options

Exit codes: 0 PASS, 1 usage, 2 verify FAIL, 3 unsupported layout / other.

Microcode swap (GUI Ctrl+M, or CLI --ucodeswap):
  * Point the dialog (or --from) at another UEFI ROM. Both ROMs are scanned
    for CPU microcode containers; newer/covering containers in the source are
    spliced into the target.
  * Chipset-era check: the tool compares the CPU-sig signature families of
    both ROMs. No shared family = exit 3 / a refusal in the dialog, because
    microcode from a different CPU era is likely useless. --force / the
    "Force swap" checkbox overrides it.
  * Same-chipset boards of different vendors are the normal case (e.g. a
    Gigabyte Z77 ROM fed by an ASRock Z77 ROM).

Tier-2 notes in this build:
  * No --sec is required on any board. RomSaveMode auto-selects the target:
    largest decoded LZMA section, retargeting to the Setup-GUID section or -
    when no Setup GUID exists (F4b class) - to the most-HII section.
    --selftest likewise auto-picks the largest decoded section.
  * A missing/typo'd ROM path is a clean usage error (exit 1), not a stack trace.
  * Image-swap budget failures now distinguish "image never fits the record
    budget" from "fits budget but busts the store stream floor", with sizes
    and overshoot.

Verification: 97-board sweep (run-8, 63 Intel + 34 AMD) - 589 checks 0 FAIL;
every noedit save is byte-identical to factory. 14 boards are honest exit-3
(no decoded LZMA section: legacy-only dumps, pre-FFS images, FV-full Z77/Z97).
Run-9 (after the no-bind switch notice) re-swept all 97: matrix identical to
run-8 (0 regressions, 0 verdict changes). GUI: all 34 AMD boards fresh-launched
- 27 bind with a populated editor tree, 5 legacy-only dumps (zero _FVH) and 2
metadata-only boards show the FFS-tree window with an explicit verdict; the same
no-bind classes exist on the Intel side (7 legacy dumps), so it is not
platform-specific. Harness + artifacts: C:\ai\uefitool\diag\verifyb
(summary-run8/9.txt, logs-run8/9, out-run8/9), diag\verify14, GUI sweeps in
diag\guitree (amsweep2/3_results.txt, mbswitch.ps1).
Packaging 2026-12-21: self-contained (119 MB) -> framework-dependent
(1.3 MB, system .NET 10 Desktop Runtime). Managed + native assembly bytes
unchanged; smoke_size.sh re-ran --selftest, golden --browser and the
4-board ladder on the new package - every output byte-identical.

Attribution: the Form Browser and the HII-editor UX are inspired by
boringboredom/UEFI-Editor (https://github.com/boringboredom/UEFI-Editor; no
license file upstream as of 2026-12-21). FormBrowser.cs is an original
implementation written against the binary op format (rules R1-R13 in its file
header), cross-checked against the site's parseData() behavior; no code is
copied from it.