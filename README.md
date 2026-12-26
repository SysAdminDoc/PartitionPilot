![PartitionPilot header: a disk layout drawn like a plan, with a new partition outlined in the free space before it's created](assets/marketing/readme-hero.png)

# PartitionPilot

Inspect Windows storage and review a plan before anything changes.

![Version](https://img.shields.io/badge/version-0.9.28-19C8FF)
![License](https://img.shields.io/badge/license-MIT-5EE0A0)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-F4C96A)
![.NET](https://img.shields.io/badge/.NET-10-7C3AED)

<p align="center">
  <a href="https://ko-fi.com/X8K126YVER">
    <img height="42" src="https://storage.ko-fi.com/cdn/kofi2.png?v=3" alt="Buy me a coffee on Ko-fi" />
  </a>
</p>

<p align="center">
  <sub><em>If this project helps you, a coffee helps me keep working on it.</em></sub>
</p>

[Download the latest release](https://github.com/SysAdminDoc/PartitionPilot/releases/latest) · [Read the safety model](#safety-model) · [Use the CLI](#command-line)

PartitionPilot brings disk layout, drive health, recovery evidence, and imaging into one Windows workspace. Changes sit in a pending plan until you apply them. The same safeguards are available through the included `pp.exe` command-line tool.

## Why use it

Use PartitionPilot when a storage job needs more context than a partition list. Keep the plan beside drive health and recovery evidence, then review each change before you apply it.

PartitionPilot keeps the evidence visible:

- A proportional disk map sits above the exact partition table.
- Destructive work is queued, reviewed, and identity-checked before execution.
- Recovery snapshots and image manifests record what was captured.
- Health data combines Windows storage APIs with clear advisory thresholds.
- GUI and CLI workflows share the same planning and safety services.
- Simulation mode provides realistic product data without touching a real disk.

| Question | PartitionPilot's answer |
| --- | --- |
| What will change? | A pending operations queue shows the plan before anything runs. |
| Is this still the same disk? | Size, serial, path, bus, and unique ID checks guard restore and clone work. |
| Can I inspect first? | Restore, layout, and recovery commands default to a dry run. |
| Where did the result come from? | Logs, manifests, checksums, and redacted support bundles preserve evidence. |

## See the real product

These screens come from the production WPF interface running against PartitionPilot's built-in simulated disks. No mock dashboard was substituted for the app.

<table>
  <tr>
    <td width="50%">
      <img src="assets/screenshots/02-disk-health.png" alt="Disk health and SMART view"><br>
      <sub><strong>Disk health.</strong> SMART readings, alignment, temperature, wear, and self-test controls in one view.</sub>
    </td>
    <td width="50%">
      <img src="assets/screenshots/03-maintenance-tools.png" alt="Windows disk maintenance tools"><br>
      <sub><strong>Maintenance tools.</strong> File-system repair, TRIM, conversion, wipe, boot repair, and benchmarking with explicit targets.</sub>
    </td>
  </tr>
  <tr>
    <td colspan="2">
      <img src="assets/screenshots/04-imaging-and-cloning.png" alt="Disk imaging and cloning workspace"><br>
      <sub><strong>Imaging and cloning.</strong> Create or restore WIM and VHDX images, encrypt captures, and run sector-level clones behind clear warnings.</sub>
    </td>
  </tr>
</table>

## Core workflows

### Plan partition changes

- Create, delete, format, resize, extend, split, hide, or assign a drive letter.
- Initialize RAW disks as GPT.
- Review 4K alignment and unsupported file-system limits before native tools run.
- Keep several changes in one pending queue, then apply them in order.

### Check drive health

- Read NVMe SMART log page `02h` and the ATA Device Statistics log through documented Windows storage calls.
- Review temperature, spare capacity, media errors, sector counts, total writes, and vendor attributes.
- Track SMART history and surface degradation trends.
- Run `smartctl` short or extended self-tests when the selected device supports them.

### Recover a layout

- Save point-in-time partition snapshots with JSON export.
- Compare a snapshot with the current disk before building a restore plan.
- Scan for lost partitions in fast mode or use a resumable sector-by-sector deep scan. It finds BitLocker volumes too, and an NTFS volume whose first sector was overwritten, from the copy of the boot sector NTFS keeps at the end. "Find lost partitions" on the Partitions tab shows the names in a find's root folder (NTFS, FAT and exFAT, read straight from the disk) so you can tell it's yours, then queues it back into the partition table at its exact start and size, without formatting it.
- Block restore when the target no longer matches the recorded disk identity.

### Work with images and clones

- Mount ISO, VHD, and VHDX images.
- Create VHD or VHDX virtual disks from the desktop interface.
- Capture volumes to WIM or VHDX from a VSS snapshot.
- Encrypt image containers with AES-256-GCM.
- Validate sidecar manifests and image hashes before a target is cleared.
- Audit Windows bootability after restore or clone work. The audit also reads a copy of the cloned Windows' registry, so it can tell you when the storage driver for the new disk's bus won't load at boot (the usual cause of INACCESSIBLE_BOOT_DEVICE after moving to NVMe) or when C: still points at the old disk, along with the `reg` commands that fix it. For the running Windows it also shows how full the Recovery partition is and warns when Windows RE updates won't have room.
- Give a cloned disk its own disk ID and rebuild its boot files, so it no longer collides with the original.
- A clone or restore of Windows ends with a reminder to use the copy on one PC only, or Sysprep it first. On Windows 11 24H2 and later, copies of one install that weren't Sysprepped fail network sign-ins with each other ([KB5070568](https://support.microsoft.com/help/5070568)).

### Diagnose and maintain Windows storage

- Explain the file that is holding back a volume shrink.
- Convert MBR to GPT, repair a file system, send TRIM, or run a surface test.
- Check whether a USB stick or memory card really holds what it says. Fake-capacity flash reports a size it can't store, and files written past the real end vanish or overwrite older ones. The check tests about 600 spots spread across the disk in a few seconds instead of filling it, then puts the original data back.
- Create Dev Drives and run DiskSpd-backed benchmarks.
- Export a support bundle that redacts serial numbers and user paths.

## Install

PartitionPilot supports 64-bit Windows 11 (24H2 or later, or 23H2 in the Enterprise and Education editions) and the Windows 10 editions .NET 10 supports: Enterprise LTSC 2021 and IoT Enterprise LTSC 2021. Enterprise LTSC 2019 and LTSB 2016 are on .NET's list too, but some features need Windows 10 version 2004 or later. Windows 10 22H2 Home and Pro still run the app, though they sit outside .NET's support and their security updates (through Extended Security Updates) end on October 12, 2027. Run `pp diag` to see which of these your PC is.

1. Open the [latest release](https://github.com/SysAdminDoc/PartitionPilot/releases/latest).
2. Pick one way to install:
   - `PartitionPilot-0.9.28-Setup.exe` installs for your Windows account only, under `%LocalAppData%\PartitionPilot`, and doesn't ask for admin rights. It's the usual choice on a PC you use by yourself.
   - The `-AllUsers.msi` file installs once for everyone on the PC, under `C:\Program Files\PartitionPilot`, and needs admin rights to install. Pick it on shared or managed PCs and wherever Administrator Protection is on. The app runs elevated for disk work, and only administrators can change files under Program Files, while any program you run can change files in your own profile. It deploys through Group Policy or Intune like any other MSI.
   - The portable ZIP runs from any folder without installing.

   Install with Setup or the MSI, not both. Either one updates itself the same way. If an update gets cut off while it's being applied (a crash or a power cut) and the Start menu shortcut stops opening the app, run the latest Setup again. It finishes the job, and your settings stay as they were.
3. Start in the standard read-only session for inspection. Use **Run as admin** only when a write operation needs elevation.

The current release is not Authenticode-signed yet (see the [code signing policy](#code-signing-policy)). Windows may show SmartScreen the first time it runs. Each release publishes GitHub's server-side digest, and the project also produces SHA-256 manifests during local packaging.

### Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

Signing is being set up, so releases stay unsigned until the first signed one ships. After that, every signed file is built from this repository on GitHub's own runners by [the release workflow](.github/workflows/release-signed.yml), with the signing rules in [packaging/signpath](packaging/signpath/), and each release is approved by hand before it's signed.

- Committers and reviewers: [SysAdminDoc](https://github.com/SysAdminDoc)
- Approvers: [SysAdminDoc](https://github.com/SysAdminDoc)

### Privacy

PartitionPilot doesn't collect telemetry or analytics, and nothing it sends identifies your PC. Only two things in it go online:

- When the desktop app opens, it asks GitHub whether a newer release is out. If there is one, it downloads it from GitHub and installs it the next time the app restarts. That goes for the portable ZIP as much as an installed copy. The first time you open it, a bar at the top asks whether to do this at all, and nothing goes out until you answer. Each Windows user gets asked once, and the answer is kept for that user only, under `HKCU\Software\SysAdminDoc\PartitionPilot`.
- The first benchmark, in the app or with `pp benchmark`, downloads Microsoft's DiskSpd from its GitHub release page.

Neither request carries anything about your PC or its disks. Logs and support bundles stay on your PC as files you can share yourself, and the `pp` command-line tool never checks for updates.

You can turn the update check off with the **Check for updates** switch in the app's top bar. Managed PCs can set it for everyone with the `CheckForUpdates` policy, either from the Group Policy template in [packaging/policy](packaging/policy/) or as a DWORD under `HKLM\SOFTWARE\Policies\SysAdminDoc\PartitionPilot` (0 turns it off, 1 keeps it on). A policy value locks the switch.

### What the installer includes

- `PartitionPilot.exe`, the desktop app.
- `pp.exe`, the scriptable CLI.
- A self-contained .NET 10 runtime.
- WPF's native drawing libraries, next to the app instead of inside it, so nothing gets unpacked to your temp folder when it starts.
- The Velopack update channel used by installed copies.

## Command line

The included CLI uses the same core services as the desktop app.

```powershell
pp disks --json
pp partitions --disk 0
pp health --json
pp shrink-blockers --drive C
pp recovery-scan --disk 1 --mode fast --files
pp diagnostics
pp mbr2gpt --disk 0
pp image create --drive D --output E:\backups\data.wim
```

`pp mbr2gpt` runs MBR2GPT's own validation and, when it refuses the disk, says why in plain words: more than three primary partitions, two partitions marked Active, an extended partition, a partition type Windows doesn't know, or missing administrator rights. It changes nothing. The app's Convert MBR to GPT tool gives the same reasons, and when the cause is a second Active partition it queues clearing that flag on the Partitions tab for you to apply.

`pp image create` copies the volume from a shadow copy, so files that are open come out as they were at that moment. `--encrypt` asks for a password and encrypts the image, and `--allow-live` captures the volume anyway when Windows can't make a shadow copy.

Destructive commands print a plan first. Add `--apply` only after review.

```powershell
pp restore-snapshot --file .\snapshot.json --disk 2
pp apply-layout --file .\layout.json --disk 2
pp wipe --disk 2 --passes 1 --report .\reports\
pp clone --source 2 --dest 3 --rescue --map D:\rescue\disk2.map
pp capacity-check --disk 4
pp image restore --image D:\backups\data.wim --disk 2
```

These are dry runs. Applying a plan requires `--apply`, then a typed confirmation.

`pp capacity-check` only runs on USB disks and memory cards. Each pass saves the blocks it's about to test to a recovery file under `C:\ProgramData\PartitionPilot\capacity-check`, writes its markers, reads them back in random order and puts the saved data back, and Ctrl+C stops it only after that. If the stick is pulled out part way, plug it back in and run `pp capacity-check --disk N --restore <file> --apply` with the file the error names. It exits with 0 for a genuine disk and 2 for one that holds less than it reports.

A rescue clone with `--map` (or a map file picked on the Disk Cloning tab) keeps a GNU ddrescue map of what it has read. If the failing disk drops off or you stop the copy, run it again with the same map and it carries on from there, then rereads the blocks that failed one sector at a time. `ddrescueview` can open the map, and a map made by ddrescue itself works too. Keep it on a third disk: the app refuses a map on the source or the destination.

Every wipe and NVMe sanitize leaves an erase report: a JSON file and a printable HTML page with the fields NIST SP 800-88r2 asks a sanitization certificate to record (make, model, serial, media type, method, technique, tool version, how it was checked and the result), plus blank lines for whoever performed and validated it. The page carries the SHA-256 of the JSON, so anyone can check that the two still match. The app saves them in `Documents\PartitionPilot\Erase reports`, and `pp wipe` writes them where `--report` points. The method (Clear or Purge) is only filled in when the read-back or the drive's own status confirmed the erase.

Some jobs can't run on the disk Windows is running from: wiping or sanitizing it, restoring an image onto it. `pp rescue-media --output D:\pp-rescue.iso` builds a bootable WinPE ISO with pp on it that starts into a command prompt and runs `pp diagnostics --rescue`. It needs the Windows ADK's Deployment Tools and its Windows PE add-on (`winget install Microsoft.WindowsADK` and `winget install Microsoft.WindowsADK.WinPEAddon`) and an elevated prompt, and it takes a few minutes. Burn the ISO or write it to a USB stick with Rufus or Ventoy. Its boot files are signed with the Windows UEFI CA 2023. A PC that's never had that certificate added needs `--signing-2011`.

### Exit codes

| Code | Meaning |
| ---: | --- |
| 0 | Completed successfully |
| 1 | Failed after execution began; the target may be partially written |
| 2 | Completed with warnings |
| 3 | Invalid command or argument |
| 4 | Target not found |
| 5 | A required precondition failed |
| 6 | A safety guard blocked the operation before writing |
| 7 | Cancelled at confirmation |
| 130 | Stopped part way with Ctrl+C: a recovery scan (a deep scan saves its resume state) or a wipe |

Run `pp` without arguments to see every command. JSON output is available for automation.

## Safety model

PartitionPilot handles operations that can erase data. It treats that as the product's central design constraint.

- Write actions require elevation. Inspection works in a standard session.
- Partition edits stay pending until you apply the queue.
- Wipe, restore, and clone flows require a fresh pre-destruction snapshot.
- A sector clone locks the source disk's volumes for the whole copy, and it won't clone the disk Windows is running from or one that holds a page file. Use Create Image for those.
- Disk identity is checked again immediately before execution.
- BitLocker and Storage Spaces preflights can stop an unsafe plan.
- Boot repair and MBR to GPT won't run while BitLocker protection is on, since the next restart would stop at the recovery key prompt. After a conversion and the switch to UEFI, Renew BitLocker Protector re-creates the TPM protector and turns protection back on.
- Unsupported file-system operations are rejected before DiskPart or PowerShell starts.
- Long-running work can be cancelled and writes structured audit records.

Keep a current backup before changing partition boundaries, restoring an image, or wiping a device. No partition manager can replace a backup.

## No kernel driver

PartitionPilot installs no kernel driver.

Its direct NVMe and SATA health reads use `IOCTL_STORAGE_QUERY_PROPERTY`, a documented Windows interface. LibreHardwareMonitor is included for additional vendor attributes, but PartitionPilot enables only its storage category. The vulnerable WinRing0 path used for CPU, GPU, and motherboard sensors is not loaded.

`smartctl` is optional. PartitionPilot reports its path and version when it is available, and explains what is missing when it is not. It only uses a copy under Program Files (the smartmontools installer's default), because it starts it with administrator rights. A copy somewhere else on your PATH is ignored unless an administrator names it with the `SmartctlPath` policy in `packaging/policy`.

## Privacy and network use

Disk inventory, SMART readings, snapshots, and activity logs stay on the machine. PartitionPilot does not send drive data to an analytics service.

Network access is used for two explicit jobs:

- Checking GitHub Releases for an app update.
- Downloading Microsoft's DiskSpd utility when you choose a benchmark and it is not already installed.

Support bundles are created locally. Before export they redact user paths and device serials, including the disk IDs and device paths that can carry one (UniqueId, Path, Location, EUI and WWN numbers).

## Build from source

Requirements:

- Windows 11, or one of the Windows 10 editions listed under [Install](#install).
- .NET 10 SDK.
- Administrator access only for tests that exercise real storage writes.

```powershell
git clone https://github.com/SysAdminDoc/PartitionPilot.git
cd PartitionPilot
dotnet build .\src\PartitionPilot\PartitionPilot.csproj -c Release -m:1
dotnet test .\tests\PartitionPilot.Tests\PartitionPilot.Tests.csproj -c Release
```

Publish the desktop app and CLI:

```powershell
dotnet publish .\src\PartitionPilot\PartitionPilot.csproj -c Release -r win-x64 --self-contained true
dotnet publish .\src\PartitionPilot.Cli\PartitionPilot.Cli.csproj -c Release -r win-x64 --self-contained true
```

The release build also creates the Velopack setup program, full update package, release index, portable ZIP, and checksum manifests.

## Reproduce the screenshots

The capture tool starts the production interface on a private Windows desktop, enables built-in simulated disks, forces software rendering, and saves the same four marketing states used above. It refuses to run its worker on the interactive desktop.

```powershell
dotnet run --project .\tools\PartitionPilot.MarketingCapture\PartitionPilot.MarketingCapture.csproj -c Release -- --output .\assets\screenshots
```

Add `--theme light` for the light theme, or `--theme contrast` to see the contrast theme's layout drawn in your PC's current system colors. `--width 1280` (any width from 1000 to 3840 pixels) checks the layout at another window size.

## Languages

The interface includes English, German, Spanish, French, Japanese, and a pseudo-locale for translation review. Language changes apply immediately and are remembered between runs.

`pp.exe` prints in English, so its output reads the same in a pasted bug report and a quick `findstr`. The exceptions are disk names, disk identity text and the reason inside a refusal ("Clone blocked: ..."), which follow the Windows display language. With `--json` everything is English. Saved support files (the recovery plan, the recovery notes, the HTML health report) and the activity log are English too.

You can add a language without building anything. Run `pp export-strings --output pt-BR.json` to get every English text as JSON, translate the values, and put the file in a `Languages` folder next to `PartitionPilot.exe` (and `pp.exe`). The file name is the culture name, so `pt-BR.json` for Brazilian Portuguese or `pt.json` for Portuguese in general. The language shows up in the selector the next time the app starts, and any key the file leaves out keeps its English text. Keep each `{0}`-style placeholder: a text whose placeholders don't match the English is skipped, and the activity log names it. A file named after a shipped language (`de.json`, say) overrides the built-in text for the keys it holds.

## Themes

Dark, light, or whatever Windows uses, from the theme button in the header. With a Windows contrast theme on, the app switches to that theme's colors no matter which one you picked, and it follows you when you turn contrast on or off or pick a different contrast theme.

## Brand assets

The storage-route icon is the selected PartitionPilot identity. The [untouched master](assets/brand/partitionpilot-selected-master.png) preserves the original artwork, while the [concept archive](assets/brand/concepts/) keeps all three reviewed directions. [selection.json](assets/brand/concepts/selection.json) identifies the selected source. Use the production mark and icon sizes elsewhere in `assets/brand/` for product integration.

## License

PartitionPilot's own code is available under the [MIT License](LICENSE). Bundled libraries keep their original terms; see [third-party notices](THIRD_PARTY_NOTICES.md) for licenses and source links.
