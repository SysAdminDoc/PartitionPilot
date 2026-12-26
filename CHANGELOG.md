# Changelog

## Unreleased

- New `pp rescue-media` builds a bootable WinPE ISO that starts into pp, for the jobs that can't run on the disk Windows is running from. It adds the WMI, storage, PowerShell, DISM and BitLocker parts of WinPE that pp needs, carries wimlib along, and boots with files signed by the Windows UEFI CA 2023 (`--signing-2011` for PCs without that certificate). It needs the Windows ADK and its Windows PE add-on.
- New `pp image create` and `pp image restore` commands capture a volume to a WIM or VHDX image and write one back onto a disk, encrypted images included. A restore from the command line gets the same disk identity check and partition table snapshot as one from the Disk Cloning tab.
- Creating a VHDX image works now. The new virtual disk was attached blank, with no partition table, volume or drive letter, so every capture stopped at "Could not resolve a drive letter for the mounted VHDX target". Past that, the copy pointed robocopy straight at the shadow copy's device path, which it can't open ("ERROR 53 Accessing Source Directory"), so the image held no files. It reads the shadow copy through a temporary folder link now.
- Restoring an image onto a disk that has no partition table yet doesn't stop at the clear step anymore, and the restore refuses the disk Windows is running from before it changes anything.
- Resize, Split and Merge work on NTFS volumes. PartitionPilot read the file system code Windows reports against the wrong table, so on a real PC every NTFS volume showed as Unknown and those actions refused it as an unknown file system. FAT32 volumes showed as ReFS, which also kept them out of the Tools tab's FAT32 list.
- BitLocker status is read now. The query asked Windows for a field Win32_EncryptableVolume doesn't have, so it failed every time, and on a PC with an encrypted volume the lock check left out the field Windows needs to answer it, which threw the rest of the list away. The partition list never showed a BitLocker state, and the warning before a clone, an image restore or a wipe overwrites a BitLocker-protected volume never appeared.
- The standard read-only session doesn't put a red Error in the activity log on every refresh anymore. Windows only shows BitLocker state to administrators, which is expected there, so the log now gets one note saying to use Run as admin to see it.
- A deep recovery scan finishes now. Its last few reads ran past the end of the disk, which Windows refuses, so every deep scan stopped a few sectors short, called itself partial and left a resume file behind.
- A new deep recovery scan doesn't pick up an old one's leftovers anymore. A scan that was stopped right as it finished left a resume file at the end of the disk, and the next deep scan "resumed" from there: it read nothing, finished in no time and listed the old scan's partitions. A resume file now also has to match the start of the disk, so one saved before the disk was wiped or repartitioned starts a new scan instead of mixing in partitions that are gone. The Lost Partitions window only says it'll carry on when there's something left to carry on with.
- `pp partitions` fills in the Label, Free and FS columns, and Details shows the page file and BitLocker state. Those columns were always blank.
- More of the Disk Health and Snapshots tabs follow the language you pick. The SMART attribute names, their explanations and severities, the warnings list, the trend list and temperature alerts were English in every language, and so was the snapshot comparison. The disk identity labels in confirmations (serial, path, location) translate now too, and so do the partition type and status words (Basic, Reserved, Recovery, Boot, Pagefile, the BitLocker state) in the partition list, the disk map and a snapshot's partitions. In German and French the Snapshots buttons squeezed the tab's title into a column one letter wide on a smaller window; they wrap onto their own row now. Switching languages while the app is open redraws these, along with the snapshot summary and a comparison or restore plan that's already showing. The activity log and `pp --json` stay English.
- Formatting a partition asks in your language now. Both format confirmations (the one for a Boot or System partition and the last "all data will be erased" one) were English whatever language you'd picked, and so were the notes the Partitions tab shows when no partition is selected or there's no room to create or split one. The empty disk map, its hover text and what screen readers hear for the disk map and the Disk Usage treemap were English too.
- A copy started with a `portable.txt` beside the exe keeps all of its files there now. The rated endurance setting, saved health reports, a recovery scan's resume file, the downloaded DiskSpd and the theme setting still went to `C:\ProgramData\PartitionPilot`. `pp diagnostics` reports the folder actually in use and says when it's in portable mode.
- Releases include a per-machine installer, `PartitionPilot-<version>-AllUsers.msi`, next to the per-user Setup. It installs under `C:\Program Files\PartitionPilot`, where only administrators can change the files, instead of your own profile folder, which any program you run can write to. That matters for an app that runs elevated, and Microsoft's Administrator Protection guidance asks for it. The MSI updates itself the same way Setup's copy does, and it can be deployed through Group Policy or Intune.
- Setup and the updater move to Velopack 1.2.161. Uninstalling shows a progress window now instead of nothing, Windows Settings shows how much space PartitionPilot takes under Installed apps, and Setup itself is a 64-bit program.
- Translations can live in plain files now. Drop a `pt-BR.json` (or any culture's file) into a `Languages` folder next to the exe and the language appears in the selector, with the file's text for the keys it holds and English for the rest. `pp export-strings` writes every English text as a starting file. A text whose `{0}`-style placeholders don't match the English is skipped and named in the activity log, so a slip in a translation can't hide the detail in an error message.
- New capacity check for USB sticks and memory cards, on the Tools tab and as `pp capacity-check`. Fake-capacity flash reports a size it can't store, so files written past the real end disappear or land on top of older ones. The check saves about 600 evenly spaced 4 KB blocks, writes a unique marker into each, reads them back in random order and puts the original data back, then narrows down where the real capacity ends. It also catches drives that wrap back to the start, and the saved blocks stay in a recovery file until they're back, with `pp capacity-check --restore` for a stick pulled out part way. Internal disks are refused.
- Refreshing the Tools tab while it's open no longer blanks the drive boxes. Each Volume and Drive box came back empty with a red error border while still holding its old letter, so Run Check or Run benchmark worked on a drive the box didn't show. The disk pickers, the wipe target among them, now also keep the disk you chose instead of jumping back to the first disk. The Disk Cloning tab had the same problem and dropped the restore target and both clone disks, and Disk Usage blanked its Drive box. A picker keeps a disk only while its number still belongs to the same physical disk, so a different stick that comes back under the same number after a re-plug isn't picked for you.
- `pp` output no longer uses dashes as separators ("Dry run. Add --apply to execute.", "SMART history for Disk 1").
- When a clone or image restore copies Windows, the completion message (and `pp clone`) now tells you to use the copy on one PC only or Sysprep it first. Windows 11 24H2 and later break network sign-ins between copies of one install that weren't Sysprepped, and the symptoms (repeated password prompts, Remote Desktop failing) don't point back at the clone. A clone checks its source disk for Windows, since a clone with a clashing disk ID comes up offline.
- Built on the .NET 10.0.16 runtime (December 2026 servicing), which fixes 23 security issues in .NET, among them an async socket bug on Windows rated 8.1. PartitionPilot carries its own copy of .NET, so these fixes only reach you through a new build. `pp version` now says which runtime your copy has.
- Restoring a VHDX image keeps file permissions, owners and folder timestamps now. The restore copied with plain mirror settings, so a restored Windows drive came back with default permissions on every file. It uses the same copy settings as the capture now, and falls back to permissions and owners only when Windows doesn't grant the audit right. Junctions and symbolic links survive a VHDX capture and restore too. Both copies have to skip them so they don't loop through a junction like "Documents and Settings", and every one used to go missing from the image. They're put back afterwards, pointing where they pointed before.
- Disk images mount read-only, both on the Disk Images tab and during a restore. Windows mounts a VHD or VHDX writable unless told otherwise, which let it change the backup you were reading. Tick "Mount writable" on the Disk Images tab when you do want to change an image.
- "Wipe entire disk" really overwrites the disk now. It used to remove the partition table, zero the first and last megabyte and then say the disk had been wiped, so your files were still there for any recovery tool to find. Now it writes zeros to every sector from the first to the last, reads the whole disk back, and only calls it wiped when every byte it read is zero. If a write fails, or the read-back finds bytes that aren't zero, the result says where and tells you not to treat the disk as wiped. The disk Windows is running from is refused.
- The multi-pass wipes write raw sectors too, and they're called "3 passes" and "7 passes" now instead of "DoD". The old ones formatted the disk and filled a temporary file until the first write error, which they took to mean the disk was full, so a failing disk counted as wiped and nothing outside that one partition was ever written. Now every pass covers the whole disk (random data, then zeros on the last pass) and the disk is read back the same way as the single pass. A note under the choices explains that one pass is enough for a hard disk, and that SSDs, USB sticks and memory cards keep old data where no overwrite reaches.
- The old quick behavior is still there as "Clear partition table (quick)", and it says what it does: the partitions go, the file contents stay and can be recovered.
- The bootability audit after a clone or restore, and `pp boot-audit`, now look inside the copied Windows' registry for two problems that stop a copy from starting. One is the storage driver for the disk's bus (NVMe or SATA) not being set to load at boot, which ends in INACCESSIBLE_BOOT_DEVICE even when the boot files are fine. The other is C: still assigned to the partition the copy came from, so Windows would come up under another letter. Each finding shows the exact value and the `reg` commands that correct it, and the audit doesn't change anything itself. It reads a copy of the registry file in a folder only administrators can open, and deletes it afterwards. For a disk in a USB enclosure it checks both drivers and words the result as a note, since the disk's final bus isn't known yet.
- For the Windows you're running, the boot audit now shows how big the Windows RE (Recovery) partition is and how much of it is free. Windows rebuilds Windows RE when it installs updates, so the room it needs can grow again even after the partition was made bigger. Under 250 MB free the audit warns and points you to "Make room for Windows RE" on that partition. Nothing is shown when Windows RE is off or lives on the Windows partition itself.
- "Find lost partitions" on the Partitions tab runs the lost-partition scan from the app, with progress, a Stop button, and deep scans that carry on where they stopped. Pick a find and you'll see the names in its root folder, read straight from the disk for NTFS, FAT and exFAT volumes, so you know it's the partition you lost before anything is written. "Restore to partition table" queues a new entry at the find's exact start and size with no format, and a copy of the partition table is saved before it's applied. A find that overlaps an existing partition is refused, and if Windows places the entry anywhere other than asked, it's removed again and you're told. `pp recovery-scan --files` lists the same root folders.
- `pp` returns the exit codes the README lists in every command now. An unknown command or a missing or bad argument gives 3, a disk or file that isn't there gives 4, a layout file that can't be used gives 5, a disk identity check or a blocked layout plan gives 6, and saying no at the YES prompt gives 7. Several commands still returned 1 for all of these, which scripts read as "failed partway, the disk may be half written". `pp plan --apply` also checks the disk's identity before it starts, so a swapped disk is reported as blocked rather than failed.
- The lost-partition scan stopped reporting Linux and Mac volumes that aren't there. It used to take a two-byte ext or HFS+ signature on its own as a find, and random data matches that often enough that a quick scan of a well-used 1 TB disk listed 44 of them, some claiming hundreds of terabytes. A find now needs a superblock or volume header whose numbers add up, and ext and HFS+ volumes get their real size. ext3 volumes are named correctly too; they used to show as ext2.
- The lost-partition scan finds BitLocker volumes now. They used to show up as FAT32 with no size, because BitLocker's boot sector carries a "FAT32" label. They're listed as locked BitLocker volumes, with the size read from BitLocker's own metadata, and BitLocker To Go drives are recognized as well.
- The scan also finds an NTFS volume whose first sector was overwritten, using the copy of the boot sector NTFS keeps in the partition's last sector, and it locates the volume's start by finding the first record of its file table. The fast scan checks the last sector before every 1 MB boundary for these copies in the same reads. When both copies are there, the result shows one volume with its exact length instead of listing the copy at the end as a second volume. An NTFS boot sector whose file table isn't where it points (a stale copy, usually) is listed at 50% instead of 95%.
- A rescue clone can keep a map file now, so a failing disk that disconnects halfway doesn't mean starting over. Pick a map file on the Disk Cloning tab, or add `--map <file>` to `pp clone --rescue`. The first pass copies everything that reads cleanly and sets failed blocks aside instead of grinding on them. A second pass then rereads those blocks one sector at a time. The map is saved every 5 seconds and when the copy stops, and running the clone again with it skips what's already copied. It uses GNU ddrescue's map format, so `ddrescueview` can show it and a ddrescue map can be continued here. A map made for other disks, or kept on the source or destination disk, is refused. Ctrl+C stops `pp clone` cleanly now and saves the map on the way out (it used to end the program on the spot, so everything copied since the last save had to be copied again), and `pp clone` shows how far along it is while it copies.
- Each wipe and NVMe sanitize now leaves an erase report you can hand to whoever asked for the disk to be cleaned. It's a JSON file plus a printable HTML page with the fields NIST SP 800-88r2 lists for a sanitization certificate: the drive's make, model, serial and media type, the method and technique, the PartitionPilot version, how the erase was checked and the result, and blank lines for the people who did it and checked it. The page shows the SHA-256 of the JSON so the two can be matched later. Clear or Purge is only written down when the read-back or the drive's status log confirmed the erase; a failed or unconfirmed one says so and claims no method. The app saves reports in `Documents\PartitionPilot\Erase reports` and names the file in its summary, and `pp wipe --report <path>` writes one from the command line.
- `pp wipe` writes raw sectors the same way and reads the disk back, and `--passes N` runs exactly N passes (it used to run three for anything but seven). `pp wipe --disk N --verify-only` reads a disk without opening it for writing and prints how many bytes aren't zero and where the first one is.
- Before an update downloads, the app can now check it against the release's signed manifest: the signature, the expiry, that it isn't older than what you're running, and that the package's hash is listed. A release key isn't built in yet, so for now the status bar says the update came over an unsigned channel and only the feed's checksum was checked. Once a key is built in, an update whose manifest doesn't check out isn't downloaded and the status bar says so.
- Support bundles no longer leak disk serials through the partition snapshots inside them. A disk's UniqueId, device path and location were copied as they were, and for many drives those hold the serial number or WWN (a USB stick's instance id, an NVMe drive's EUI). They're masked now, in the snapshots and in the activity log.
- A sector clone now tells you when the copy carries the same disk ID as the source, which it always does. With both disks connected, Windows keeps one of them offline, and bringing that one online gives it a new ID that breaks its boot entries. The clone summary and `pp clone` name the shared ID and the two ways out: disconnect one disk before the next start, or use the new "Give this disk a new ID" button on the Partitions tab. That button sets a fresh ID, brings the disk online if Windows had it offline, and rebuilds the boot files of the Windows it finds on the disk. It won't touch the disk Windows is running from.
- The light theme works again. Since June the app stayed dark whichever theme you picked, because switching themes replaced the wrong set of colors and left the dark ones in charge (and every switch piled up one more copy).
- With a Windows contrast theme on, PartitionPilot now uses that theme's colors: plain backgrounds, text and borders in the theme's text color, and the theme's highlight for selected rows, hovered items and the main buttons. The title bar goes back to the theme's own colors too. Turning contrast on or off, or picking another contrast theme, updates the open window.
- When MBR2GPT refuses a disk, Convert MBR to GPT tells you why in plain words and what to do next, instead of showing the tool's raw output. It knows the common causes: more than three primary partitions, more than one partition marked Active, an extended partition with logical drives, a partition type Windows doesn't recognize, and running without administrator rights. For a second Active partition it names the partition that holds the boot files and queues clearing the flag on the other one, ready to apply from the Partitions tab. MBR2GPT's own output still goes to the activity log.
- `pp mbr2gpt --disk N` runs the same check from the command line without changing anything, and says so when the disk already uses GPT.
- Partitions on MBR disks show their real type now (Basic, Recovery, Extended and so on). Every one of them used to show as "Unknown", which also made editing an unlettered one, like System Reserved or the Windows RE partition, ask you to confirm an "unsupported partition type".
- `pp diag` names your Windows edition and version now, not just the build number, and tells you when it's outside what .NET 10 supports. For Windows 10 that's every edition except the LTSC ones, so Windows 10 22H2 Home and Pro get a note that the app still runs but their security updates end on October 12, 2027. An older Windows 11 that no longer gets updates gets a note too. The README says the same.
- The Status column in the partition list grows with the window, so a long status like "Boot, System, Pagefile, BitLocker: On (Unlocked)" isn't cut off mid-word anymore. When the window is too narrow it ends in an ellipsis, and hovering it shows the whole status.
- Screen readers now speak status changes as they happen: the status bar, the busy panels on the Tools, Disk Usage and Disk Cloning tabs, and the hex viewer's status line. You don't have to go looking for them anymore. A clone, wipe, sanitize or surface test is read out once every quarter of the way (0, 25, 50, 75 and 100 percent), not on every update, and errors in the status bar interrupt instead of waiting their turn. The status bar and the hex viewer used to give screen readers the word "Status" in place of the message, and now they read the message itself.
- Your PC no longer goes to sleep in the middle of a long disk job. Clones, wipes, NVMe sanitize, image capture and restore, the surface test, the lost-partition scan and the benchmark now ask Windows to stay awake while they run, in the app and in `pp`. A clone or wipe that the sleep timer cut off left a half-written disk behind. The screen can still turn off, and `powercfg /requests` names the job that's keeping the PC awake.
- The app no longer unpacks its native drawing libraries into your temp folder on first start. They used to be extracted to `%TEMP%\.net` and loaded from there, even by the elevated app, from a folder any program running as you could change. They ship next to `PartitionPilot.exe` now, in the installer and the portable ZIP alike.
- A Recovery partition's right-click menu has two new actions. "Make room for Windows RE" takes 250 MB from the Windows partition and rebuilds Recovery with it, following Microsoft's steps for the Windows RE update that fails when Recovery is too small (KB5028997). "Move Recovery to the end of the disk" deletes Recovery, gives the Windows partition the free space that was behind it, and rebuilds Recovery after that. Both save a snapshot of the partition table first, turn Windows RE off and back on around the change, and tell you where Windows RE ended up. They refuse when the Windows partition is protected by BitLocker or when Recovery doesn't sit right after the Windows that's running. "Make room" also leaves Recovery alone when it already has 250 MB or more free, because running it again would only take another 250 MB from Windows each time.
- Trying to delete, merge or extend a Recovery partition now points you to those two actions. Extending a Windows partition with Recovery right behind it says why it can't grow and how to fix that, instead of attempting a resize that couldn't work.
- If your PC starts Windows from an MBR disk in legacy BIOS mode, the boot audit and the "Convert MBR to GPT" tool now say so. Microsoft has said the next Windows feature update needs UEFI, so these PCs can't install it as they are. The audit's fix names the steps: convert the disk with "Convert MBR to GPT" (Validate first), suspend BitLocker beforehand if it's on, then switch the firmware's boot mode from Legacy or CSM to UEFI.
- The boot audit shows how big the EFI System Partition is, how much of it is free, and which `\EFI` folders take the space. It warns at 10 MB free or less, since Windows updates are known to fail there, and adds a note when the partition is smaller than Microsoft's 200 MB minimum.
- The boot audit finds the boot configuration on an EFI System Partition that has no drive letter, which is how Windows normally sets it up. It used to warn that it couldn't look, so a healthy PC never got a clean result. When it can't open the partition (without admin rights, for example) it still says so.
- The surface test only reads now. It used to take the volume offline and run a repair, the same thing Check Disk's offline mode does, which is the opposite of what you want on a disk you suspect is failing. Now it reads every block while the volume stays mounted, retries a failed block one sector at a time, and lists each unreadable range and each block that took longer than half a second. The result is saved as a text report too. A scan of an NTFS volume reads right up to the end of the partition, instead of listing its last 4 KB as unreadable on a healthy disk.
- `pp surface-scan --disk N` or `--volume X` runs the same read-only scan from the command line, with `--slow-ms` for the slow-read limit and `--json` for scripts. Press Ctrl+C to stop early and still get the report for what was read.
- NVMe sanitize sends the request the way Windows documents it, so your choice of block erase or crypto erase actually reaches the drive. It used to pass a bare number where Windows expects a small structure, then said the disk was sanitized without asking the drive. Now the disk's volumes are locked and dismounted first, the app reads the drive's own sanitize status log afterwards and follows its progress, and the result says what the drive reported: completed, still running (with a percentage), or failed. The disk Windows is running from is refused unless you've started from WinPE, which is the only place Windows allows it.
- `pp wipe --disk N --sanitize block|crypto` runs the same NVMe sanitize from the command line, with the drive's status as the result.
- A rescue-mode sector clone keeps every byte at the right offset after a read error. Before, a failed read could shift the rest of the copy, so files past the first bad spot landed in the wrong place on the new disk. Now a block that won't read is retried one sector at a time, only the sectors that still fail are filled with zeros, and the result lists each unreadable range by offset and size. Verification skips those ranges instead of failing on them.
- The target disk's volumes are dismounted, not just locked, before a clone writes over them, so Windows can't write its cached file system data back on top of the copy afterwards.
- The bootability check after a clone or restore, and `pp boot-audit`, now report this PC's Secure Boot state. You see whether Secure Boot is on, whether the firmware trusts Windows UEFI CA 2023, whether it has revoked the 2011 certificate, and how far Windows' own certificate update has got. Once the 2011 certificate is revoked, the check warns that older boot media and boot files signed with it won't start on this PC.
- Boot repair installs the boot files signed with the 2023 certificate (`bcdboot /bootex`) when the firmware trusts that certificate and this Windows' bcdboot knows the switch. The log says which set it picked and why.
- ReFS is no longer offered on USB disks and memory cards. From the January 2027 security update, Windows blocks ReFS volumes on removable disks, so one you formatted today would stop mounting next month. Create, Format and Split grey the option out and say why, and the Dev Drive tool, `pp plan` and layout files refuse it too. A ReFS volume that's already on such a disk is flagged in the partition list, so you can move the data off in time.
- USB disks are labeled USB now. The bus type table was off by a few rows, so a USB disk showed up as SATA and a SAS disk as a bare number. SMART self-tests on USB disks use the USB bridge mode as a result.
- Boot repair and Convert MBR to GPT now stop when BitLocker protection is on for the Windows drive you picked, or for any volume on the disk. Both change what BitLocker checks at startup, so with protection on the next restart would have stopped at the recovery key prompt. The message names the volumes and tells you how to suspend protection first.
- There's a new Renew BitLocker Protector button next to Convert MBR to GPT. After a conversion and the switch to UEFI, it re-creates the TPM protector on the Windows drive and turns protection back on, which is what Microsoft asks for after MBR2GPT. It won't run while Windows is still in legacy BIOS mode, because a protector made then would lock you out after the switch. It also wants a recovery password on the drive before it touches anything.
- When MBR2GPT stops on an encrypted volume (return code 6), the app now says that in words. A conversion that worked but couldn't restore every boot entry (code 100) shows up as converted with a warning instead of as a failure. The finished message also reminds you to switch the firmware to UEFI before the next start.
- A sector clone now locks every volume on the source disk until the copy and its verification finish, in the app and in `pp clone`. Before, the source stayed mounted and writable, so anything that changed during the copy ended up half-copied and showed up as verification mismatches. If a volume can't be locked because something has files open on it, the clone stops before it writes anything and names that volume.
- Cloning the disk Windows is running from, or a disk that holds a page file, is refused. Those can't be locked, so a sector copy of them was never consistent. The message points you to Create Image, which reads from a snapshot. You get that message even when the destination is also too small, so it doesn't look like a bigger disk would fix it.
- PartitionPilot and `pp` start Windows tools (diskpart, bcdboot, robocopy, DISM and the rest) from their fixed place under System32 now. They used to start them by name, and Windows looks in the app's folder and the current folder before System32, so a planted `diskpart.exe` could have run with administrator rights. The scripts handed to diskpart also moved out of your temp folder into a file only administrators can open.
- SMART self-tests only use a `smartctl.exe` under Program Files. Older smartmontools installers add themselves to the user's PATH, and a copy found there could be swapped by any program you run. If yours lives somewhere else, an administrator can name it with the new `SmartctlPath` policy.
- Boot repair writes the boot files to the EFI System Partition on the same disk as the Windows drive you picked. It used to take the first EFI partition Windows listed, so on a PC with two Windows disks, or with a clone still plugged in, it could rebuild the other disk's boot files and leave the one you chose unbootable. If that disk has no EFI System Partition, the repair now stops and tells you instead of touching another disk.
- The hex viewer no longer reads a real disk when the app runs with `--simulate`. It shows made-up sectors for the simulated disks instead, with a boot signature on sector 0 and a GPT header on sector 1, and reading past the end of a simulated disk fails the way a real read would.
- Simulation mode (`--simulate`) can't change a real disk anymore. Applying a queued operation, wiping, cloning, sanitizing, scanning for lost partitions, benchmarking or taking a disk image used to run the real command against the disk that had the same number as the simulated one, and with administrator rights that meant real data loss. Every one of those now stops before it starts anything and says the session is simulated. Disk Usage won't scan your real drive in simulation either, and Run as admin keeps a simulated session simulated.
- Simulation mode leaves your real files alone too. The benchmark used to fall back to its built-in test when DiskSpd was refused, and that test writes a 256 MB file to the real drive with the same letter. Simulated disks got partition table snapshots in the real backups folder, where they could push out real snapshots of the same disk number, and their SMART readings went into the real health history. Restoring an encrypted image decrypted the whole thing into the temp folder before refusing. None of that happens now, and starting a SMART self-test says it was simulated instead of telling you to install smartctl.
- More of simulation mode stays off your real files. Applying the queue no longer writes crash journals, and a simulated session doesn't show or discard the real PC's interrupted operations anymore. A rated endurance you type for a simulated disk lasts for that session only instead of replacing the real disk's setting, and browsing snapshots doesn't move damaged snapshot files aside. Export report says the session is simulated instead of saving a report and opening your browser. Sanitize, Create Image and snapshot restore say the same thing now. Before, they blamed the drive's sanitize support, offered a live capture without a shadow copy, or warned that the disk might already be cleared.
- Restoring an encrypted image no longer leaves an unencrypted copy behind in your temp folder. The restore decrypts the image there first, and that copy was only cleaned up once the restore itself got going. Stopping any earlier, say by declining the hash check or because the decrypt failed partway, left it in place. Now it's deleted on every way out.
- The radio buttons on the Disk Images and Tools tabs have space between them now. Before, each label ran right into the next button.
- More of the window follows the language you pick. The Health tab's reason line, NVMe warnings, media type and health status were still English in a translated window. So were the disk, volume and partition names in every picker, the snapshot restore plan, and the messages you get when imaging, cloning or NVMe sanitize refuses a disk. The hex viewer's read errors and the wipe's drive-letter error are translated now too. pp.exe's JSON and the files you save for support (the recovery plan, the snapshot comparison and the recovery notes) stay English on purpose, so scripts and support can read them on any PC. Sizes in them no longer follow the PC's number format either, so German Windows writes 465.66 GB there instead of 465,66 GB. pp.exe's plain output follows your Windows language, the way its confirmations already did. Some English messages read a little differently now because they share their wording with the translations.
- The Health tab's banner turns green, yellow or red again in German, Spanish, French and Japanese. It matched the English status words, so in a translated window it kept the plain panel color even for a failing disk.
- You can turn off the update check now. The top bar has a Check for updates switch, and the first time the app opens a bar asks before it contacts GitHub at all. Each Windows user answers for themselves, because the choice lives in that user's part of the registry. On managed PCs the `CheckForUpdates` Group Policy value (template in `packaging/policy`) sets it for everyone and locks the switch. Starting the app once with `--no-update-check` stores it as off, which suits scripted installs. Switching it off mid-session also stops an update download that hasn't started yet, and if the choice can't be saved the status bar says so. The README has a new Privacy section that lists everything the app sends over the network.
- Added a release workflow that builds the installer and update packages on GitHub's own runners, so releases can be signed through SignPath Foundation once the project is accepted.
- New README header and social card. They show a disk layout drawn like a plan, with the new partition outlined in the free space, instead of the old slogan panel with a cropped screenshot.
- Building from source no longer depends on having the exact .NET SDK patch the lock files were made with. A newer or older 10.0 SDK restores the same packages instead of failing in locked mode or rewriting the lock files.
- The test suite no longer checks README wording, the README hero image's hash or the design archive. Those tests failed on doc edits while the app was fine.

## PartitionPilot v0.9.28 (2026-12-07)

- Added a Japanese interface. Pick 日本語 in the language selector, or leave the selector alone on a Japanese Windows install and the app follows it. zerofrip contributed the translation in pull request 5, and every string was then checked against the English.
- The merge dialog no longer cuts off its data-loss warning or its queue button when a translation runs longer than the English. Buttons in every dialog now grow with their labels, and so do Apply all and Clear all in the pending-operations list.
- Deleting a critical partition no longer tells you to type YES in a box that only has Yes and No buttons.
- German, Spanish and French are complete now. About 360 strings that still showed up in English in those languages are translated, and the older translations were checked against the English one by one. That fixed several that read wrong, like the French Remove button and the BitLocker titles in Spanish.
- The wipe, clone, sanitize and BitLocker confirmations now appear in German, Spanish, French and Japanese. Before, they stayed in English whatever language you picked.
- More of the window follows your language. The pending-operations and log counters, the operation type under each queued entry and the tags in the summary before Apply All used to stay in English. So did the 4K alignment table on the Health tab, the warning you get when a wipe or clone target changes, and the messages shown while the queue applies.
- The delete confirmation now tells you to click Apply All, which is the button that's actually there.
- The disk picker on the Health tab sits on its own line now. With translated buttons next to it, it used to shrink until only the first few words of the disk name showed.
- The app now ships with the .NET 10.0.15 runtime and the matching Windows management packages, up from 10.0.12. That picks up Microsoft's security fixes from the October and November servicing releases.
- The README screenshots show this version, including the new Health tab layout.

## PartitionPilot v0.9.27 (2026-09-12)

- Added one version-free README hero as the first content, with the approved storage-route identity and a real private-desktop product capture.
- Chose the safety-led direction after checking two candidates at full size and normal GitHub README width.
- Preserved the previous versioned social card, source captures, approved brand concepts, rejected direction, comparisons, and final selection in the repository.
- Added regression checks for one README hero reference, selected-file parity, expected image dimensions, and evergreen visible copy.
- Refreshed the self-contained .NET runtime and matching Windows management packages to the 10.0.12 servicing release.

## PartitionPilot v0.9.26 (2026-09-07)

- Preserved all three original logo directions and an untouched copy of the selected storage-route master, with a selection record beside them.
- Tightened the README's opening copy around inspection and review, and linked the brand archive for future reuse.
- Refreshed the four production-interface captures and social preview after reviewing them beside the previous release.
- Included the project license and dependency notices in the installable packages, with source links for the MPL libraries.

## PartitionPilot v0.9.25 (2026-09-06)

### Product presentation

- Replaced the generic partition-strip icon with a distinct storage-route identity that stays readable from the Windows title bar through a 1024-pixel brand master. Every PNG now has real alpha transparency outside the icon silhouette.
- Rebuilt the README around the decisions a storage administrator needs to make before installing: what the app changes, how it verifies a target, where evidence is stored, and which operations remain dry runs.
- Added four current screenshots from the production WPF interface with realistic simulated disks. A repeatable capture tool renders those states on a private desktop and refuses to use the interactive desktop.
- Clarified two command-bar labels. `FS Support` is now `File Systems`, and `Elevate` is now `Run as admin`; the German, Spanish, French, and pseudo-locale resources stay in sync.

### Simulation reliability

- Simulation mode no longer contacts the update channel while a screenshot or UI test is running.
- Simulated SMART data now reports a matching self-test capability instead of probing for a local `smartctl` installation and showing an irrelevant setup error.
- Added a regression test that fails if simulated health checks start an external diagnostic process again.
- Velopack now runs at the real process entry point before WPF starts. Installer and update lifecycle events no longer wait for the application startup callback.

## PartitionPilot v0.9.24 (2026-09-05)

### Features

- Added a language selector to the command bar, next to the theme control. The app shipped five sets of translations with nothing in the interface to reach them, so anyone who launched into an unfamiliar language had no way out and a translator had no way to review their work. Each language is named in itself, so the entry you need stays legible even when the current language is one you cannot read.
- Switching language now takes effect immediately, without restarting. Localized text was resolved once when a window was built, so every label kept whatever language it started in. Those labels are now bound to a single notifying source, and changing language re-evaluates all of them at once.
- Localized the shell labels that come from code rather than markup. The theme button and all three status tiles were English literals, which nobody noticed while there was no way to change language; with the selector shipped they would have sat untranslated right beside it. A test now fails if one of those labels is assigned as a literal again.
- The chosen language is remembered between runs. With no choice stored, the app follows the operating system's language, matching a regional variant such as `de-AT` to German, and falls back to English for a language it has no translations for.
- Every dialog, confirmation prompt and status line in the app is now translated. Tabs, buttons and tooltips were already localized, but each of the eight tabs answered in English the moment anything finished or went wrong, including the confirmations that gate deleting a partition, wiping a disk and restoring an image over one. Runtime values go through format placeholders, so word order follows each language rather than English. Activity log entries stay in English because they travel inside support bundles.
- Numbers in translated text are formatted for the reader's language. Sizes, percentages, elapsed times and counts previously used whichever separators the invariant culture chose.

- The confirmations that gate wiping, cloning and overwriting a disk can now be translated. They are built in the shared Core library, which `pp.exe` uses too, so they could not reach the app's markup extension and stayed English no matter what language was selected. Core now resolves them through its own resource set, following the language the app sets or, for the CLI, the one Windows reports. German, Spanish and French wording for those specific warnings is deliberately not shipped yet: a softened or mangled warning in front of an irreversible operation is worse than an English one, so it waits on review by someone who reads the language.

### Fixes

- Choosing English in the language selector now switches back to English. English mapped to no culture at all, which left resource lookups following whatever language was last selected, so a user who tried German could not get back, and anyone on a non-English machine never saw English in the first place.

## PartitionPilot v0.9.23 (2026-09-04)

### Features

- Partition snapshots can now be restored instead of only printed. The Snapshots tab gained Preview Restore and Restore Table, and the CLI gained `pp restore-snapshot --file F --disk N`, both dry-run by default. A restore rebuilds every partition at its recorded offset, size, filesystem, label and letter. Previously a snapshot only produced a list of commands to retype by hand.
- A restore refuses before touching the disk when the target's identity no longer matches the snapshot, or when the snapshot does not record a filesystem for every partition. An unelevated capture often leaves the filesystem blank, and recreating an EFI System Partition as NTFS would leave the machine unbootable, so the restore asks for a fresh elevated capture rather than guessing.
- Layout specs accept an optional `OffsetKB` per partition, so a recreated table lands on the offsets the original disk had rather than repacking from the front.

- NVMe drive health no longer needs Administrator. `IOCTL_STORAGE_QUERY_PROPERTY` is defined with `FILE_ANY_ACCESS`, but the handle was opened asking for read access, and the direct NVMe read only ran as a top-up for data another provider had already returned. Unelevated, both of those providers fail with access denied, so the Disk Health tab and `pp smart` reported nothing at all on NVMe. The log page is now read with no access rights requested and used as a source in its own right. Verified on two NVMe drives from an unelevated session: temperature, wear, power-on hours, power cycles, data written and read, available spare, media errors and unsafe shutdowns all report.
- Added a SATA health path that does not depend on LibreHardwareMonitor. Drive health for SATA disks came from a third-party library or from WMI counters that need elevation, so a SATA drive often reported nothing at all. The ATA Device Statistics log is now read through the same unprivileged IOCTL the NVMe path uses, giving power-on hours, power cycles, lifetime bytes written and read, current and highest temperature, and endurance used. Statistics the drive marks unsupported are skipped rather than reported as zero. Verified unelevated against a Samsung SSD 870 EVO 4TB that previously showed no SMART data at all.
- The NVMe request now follows Microsoft's documented buffer contract: a 4144-byte buffer, `ProtocolDataOffset` measured from the start of the protocol-specific data, and the payload located through the offset and length the driver returns rather than a fixed position.

- Dropped the `CommunityToolkit.Mvvm` dependency. It supplied one base class, its upstream has had no commits since March 2026 with maintainers stating nobody is available to maintain it, and it carries an open report of `AsyncRelayCommand` crashing on .NET 10. `ViewModelBase` now implements change notification directly, with the same equality semantics, and is covered by tests.
- Bumped `System.Management` and `System.Diagnostics.PerformanceCounter` from 10.0.9 to 10.0.11 to match the current .NET servicing band. Because the app ships self-contained it carries its own runtime, so a runtime security fix reaches installed copies only when a new build is published; the release procedure now says to republish after each servicing update and to record the bundled runtime version.
- SMART queries now share one LibreHardwareMonitor instance for the life of the process instead of constructing and closing one per call. Opening one enumerates every storage device and allocates an executable code buffer for generated CPU instructions, none of which the storage-only path needs, and the temperature monitor was paying that cost once per disk every thirty seconds. The instance is closed on exit and dropped after a failure so the next query can open a fresh one.
- Pre-destruction partition snapshots are no longer deleted after 30 days. They were purged on age like any other snapshot, so the record of what a disk looked like before it was wiped, restored or cloned disappeared exactly as time made it valuable. They are now kept until 50 per disk accumulate; ad-hoc snapshots still age out. Retention reads the timestamp from the filename rather than the filesystem, which a copy or a restore resets.
- SMART history failures are no longer silent. An unreadable or unwritable history store meant trend alerts quietly stopped having anything to compare against, so a monitoring feature failed closed to "everything is fine". Read failures, unparseable files and failed quarantines are now logged.
- The CLI can now perform two of the operations a rescue actually needs: `pp clone --source N --dest N` and `pp wipe --disk N [--passes 1-7]`, both dry-run by default, requiring `--apply` and a typed `YES`, and both supporting `--json`. The WinPE rescue profile previously shipped a CLI that could inspect a disk but not act on one. Image capture and restore are still GUI-only.
- Both commands run the same gate sequence the GUI does, now shared in Core: re-verify the target's identity, save the mandatory pre-destruction partition snapshot, lock and dismount the volumes involved, then execute. A rescue path that skipped the snapshot because it took different code would be worse than no rescue path.
- Added an explanation for why a volume will not shrink further. "You cannot shrink a volume beyond the point where any unmovable files are located" is the most common complaint about Windows partitioning, and Windows already writes the answer to the Application log without showing it: Defrag event 259 names the blocking file, its last cluster and the shrink target. The resize dialog now names that file, classifies it as shadow copy storage, page file, hibernation file, NTFS change journal, search index or NTFS metadata, states how much space is blocked, and gives the command that resolves it. `pp shrink-blockers --drive C` prints the same, with `--json`. Reading the log needs no elevation.

- The CLI now returns distinct exit codes and honours `--json` when a command fails. Every failure used to be exit code 1 with prose on stderr, so a scripted caller could not tell a guard that stopped before touching the disk from an operation that failed partway through one, and a caller that asked for JSON got prose. Codes 3 to 7 all mean nothing was changed; 1 means a destructive operation may have got partway. The codes are documented in the README.

- Fixed the release UI smoke gate, which could not run at all. It invoked the UI test project with `--no-restore`, but nothing else in the build restores that project, so on a checkout where it had never been restored no result file was produced and the gate failed with "UI smoke test result was not created". a message about the symptom that hid the cause. It now restores the test project first. The fail-closed behaviour is unchanged: an all-skipped run without `-AllowHeadlessSkip` still fails.

### UX

- Added an operation search to the command bar. Eight tabs hold roughly forty operations with no way to find one by name, so anyone who knew they wanted Dev Drive or NVMe sanitize had to remember which tab it lived on. Typing filters a list and picking a result switches to the owning tab. Names come from the same localization keys the tabs use, so the search works in every shipped language rather than only English.
- The activity log is now resizable and collapsible. It occupied a fixed 184 pixels with no way to change it, which at the minimum window height took roughly a quarter of the vertical space permanently. A splitter resizes it and a button collapses it, and both survive a restart.
- The activity log's Details column now stretches to fill the pane. It was a fixed 1040 pixels inside a window whose minimum width is 1080, so the log scrolled horizontally at small sizes and never used the space on a wide one.
- The window remembers its size, position, maximised state and selected tab. A window restored onto a monitor that has since been unplugged is pulled back onto the current display instead of opening out of reach.
- The status-bar indicator now reflects the actual status. It was hardcoded green, so the shell showed a healthy dot while the text beside it reported a failure. It renders success, warning and error, and carries the severity in its automation name so a screen reader gets it without the colour.
- Removed a dead event handler left over from when the activity log was a text box.

### Testing

- Added coverage for the safety gates that had none: image destination preflight, the BitLocker capture guard, and volume locking. Each new test was checked by breaking the guard it covers and confirming it goes red, so a removed same-volume check or a `RequireLock` that stopped throwing now fails the suite instead of shipping.

### Security

- Release manifests can now be signed, and the client can verify one against a key compiled into the build. Velopack checks a package's hash and size against the feed, so whoever controls the feed controls both; a signature over the manifest itself is what survives a compromised host. Sign with `pp release-manifest --manifest-key <pem>`, and set a lifetime with `--manifest-valid-days`. Verification also refuses a manifest that offers an older version than the one installed, which blocks a rollback to a known-vulnerable build, and one past its expiry, which blocks freezing a client on a stale release list. No signing key ships yet, so the channel reports as unsigned rather than rejecting updates and stranding existing installs.

### Safety & Reliability

- Fixed VSS snapshot creation, which had never worked on Windows 10 or 11. Capture used `vssadmin create shadow`, a Windows Server-only verb, so on client Windows every image capture failed the snapshot step and fell back to an inconsistent live copy behind the degraded-mode prompt. Shadow copies are now created through the `Win32_ShadowCopy` WMI class, which works on client and server alike, and are deleted when capture finishes or fails.
- Added a diagnostics check that proves a shadow copy can actually be created and removed, rather than only listing VSS providers and writers. Both of those pass on client Windows even when creation is impossible, which is how the broken capture path went unnoticed.
- Fixed sector clones onto a larger disk leaving a broken partition table. A raw clone copies the source byte for byte, so the backup GPT header landed where the source disk ended, the primary header pointed at that stale location, and whatever backup header the destination already carried survived at its true last LBA. Windows reported such a disk as needing repair and the trailing space was unusable. Clones now move the backup header and entry array to the end of the destination, re-point the primary at them, erase the stranded copy, and widen the protective MBR.
- Fixed VHDX volume capture discarding all file security. Robocopy ran without `/COPYALL`, so every ACL, owner and audit entry was dropped and a restored image landed with inherited default permissions; it also followed junction points, and a Windows volume root carries one pointing back into itself. Capture now runs with `/COPYALL`, `/DCOPY:DAT`, `/XJ` and `/B`, and skips per-volume state that cannot be copied: System Volume Information, the recycle bin, and the page, hibernation and swap files. When the session lacks the Manage Auditing or Backup and Restore rights, robocopy refuses those switches and copies nothing at all, so capture retries with ACLs and ownership only and says so in the log rather than failing.

## PartitionPilot v0.9.22 (2026-08-24)

### Reliability

- Fixed a startup crash on the Disk Health tab: ProgressBar.Value binds two-way by default, and binding it to the read-only EndurancePercent property threw InvalidOperationException while the window loaded. The binding is now explicitly one-way. Reported and patched by an80sPWNstar in PR #1.
- Added a regression test that scans every view for default two-way bindings aimed at read-only view-model properties, so this class of crash gets caught at test time.

## PartitionPilot v0.9.21 (2026-08-12)

### Security

- HTML-encoded all dynamic SMART report values so disk metadata and attribute text cannot alter report markup.

### Reliability

- Detached Windows theme notifications before dispatcher shutdown to prevent callbacks during app exit.
- Stopped Disk Health background monitoring, canceled active health work, and released performance counters on window close.
- Centralized destructive workflow confirmations and final disk-identity checks so cloning and wipe paths enforce one safety gate.

### Correctness

- Made hex-viewer LBA addressing and reads honor each disk's logical sector size, including 4Kn media.
- Matched LibreHardwareMonitor storage devices by their Windows disk number instead of enumeration order.
- Kept the partition workspace busy state active until all overlapping disk and partition refreshes finish.
- Used exFAT's bytes-per-sector shift when estimating recovered partition sizes.
- Rejected truncated or internally out-of-bounds USN records during MFT scans.
- Returned a successful CLI exit code for boot-audit warnings while preserving exit code 2 for failed audits.

### UX

- Replaced the inline encryption password window with a focused dialog that follows active theme colors and button styles.

## PartitionPilot v0.9.20 (2026-06-30)

### Security

- Replaced `Random.Shared` with `RandomNumberGenerator` for DoD wipe random passes to provide cryptographically secure randomness.
- Migrated raw `IntPtr` kernel handles to `SafeFileHandle` in SectorCloneService, MftScanner, NvmeHealthService, PartitionRecoveryScanner, and HexViewerViewModel to prevent handle leaks on exceptions.
- Added `CryptographicOperations.ZeroMemory` for derived encryption keys in all encrypt/decrypt paths.
- Sanitized physical disk DeviceId to alphanumeric-only before using in file paths to prevent path traversal.
- Fixed WQL double-quoting in storage pool membership query that caused incorrect pool-to-disk assignment.

### Correctness

- Fixed `AsyncRelayCommand` to catch unhandled exceptions in `async void Execute` instead of crashing the app.
- Fixed `MainViewModel.CheckForUpdateAsync` to wrap the entire method in try/catch to prevent unobserved task exception crash.
- Fixed `SectorCloneService` verification to count read-length mismatches as failures instead of silently comparing partial reads.
- Fixed `NvmeHealthService.ReadUInt128AsLong` to read as unsigned and clamp to `long.MaxValue` instead of returning negative values.
- Fixed bad-sector percentage calculation dividing by megabytes instead of block count.
- Fixed `OperationCleanupScope.Dispose` sync-over-async deadlock risk with `ConfigureAwait(false)`.
- Fixed `HexViewerViewModel.RefreshAsync` and `SnapshotBrowserViewModel.RefreshAsync` modifying `ObservableCollection` off the UI thread.
- Added upper-bound validation to Create Partition and Split Partition dialogs.
- Added 64 TB cap to VHD size input to prevent `long` overflow in size calculations.
- Rejected NaN, Infinity, zero, and negative values in `PartitionPlanService.ParseSizeMB`.
- Fixed NVMe health IOCTL to validate `bytesReturned` before reading health data.
- Added MFT parent-chain cycle guard (256 depth limit) in `MftScanner`.

### UX

- Fixed `TreemapControl` labels and borders invisible in light theme by replacing frozen dark-theme-only brushes with theme-aware resource lookups.
- Fixed benchmark result associating disk 0 metadata regardless of which drive was benchmarked.

### Testing

- Added 11 tests for `ParseSizeMB` covering valid inputs and invalid edge cases.

## PartitionPilot v0.9.19 (2026-06-30)

### Operator Documentation

- Documented layout JSON fields, validation rules, target identity matching, and dry-run/apply/replace behavior.
- Documented encrypted image container compatibility, manifest rebinding, and degraded restore confirmations.
- Documented recovery scan mode tradeoffs, deep-scan resume behavior, and local release verification artifacts.

## PartitionPilot v0.9.18 (2026-06-30)

### Workflow Boundaries

- Extracted image destination preflight, BitLocker capture guards, support-bundle assembly, layout-plan generation, wipe confirmations, and clone summaries into Core workflow services.
- Updated the WPF view models and CLI plan command to call Core services instead of duplicating orchestration logic.
- Added unit coverage for layout planning, destructive prompt sequences, clone summaries, support-bundle redaction, and existing image preflight behavior.

## PartitionPilot v0.9.17 (2026-06-30)

### WinPE Rescue Profile

- Added `pp rescue-profile --output DIR [--source DIR]` to create a guarded portable rescue folder with `pp-rescue.cmd`, optional GUI launcher, operator notes, and `rescue-profile.json`.
- Added `pp diagnostics --rescue` checks for WinPE runtime detection, MSFT_Disk storage API access, BitLocker WMI/provider support, DiskPart, DISM, manage-bde, and BCDBoot.
- Added tests for rescue source validation, launcher/manifest generation, and WinPE runtime detection.

## PartitionPilot v0.9.16 (2026-06-30)

### Drive Health Metadata

- Added a curated SMART/NVMe metadata layer with attribute names, severity, operator guidance, and a visible metadata version.
- Disk Health, CLI SMART output, JSON output, and exported SMART reports now surface advisory text while preserving unknown vendor attributes as raw telemetry.
- Added tests for known ATA mappings, unknown attribute fallback, and NVMe top-level advisory generation.

## PartitionPilot v0.9.15 (2026-06-30)

### Localization

- Converted XAML visible labels, dialog strings, and automation names to `LocExtension` resource keys.
- Added source-level tests that block hardcoded XAML user-facing strings and verify every XAML localization key exists in resources.
- Preserved invariant filesystem and format-preset values with `ComboBoxItem.Tag` so localized display text cannot alter partition operations.

## PartitionPilot v0.9.14 (2026-06-30)

### UI Smoke Gate

- Added `tools/run-ui-smoke.ps1` to build the WPF app, run FlaUI simulation-mode smoke tests, and save TRX/log/screenshot artifacts under `artifacts\ui-smoke`.
- The smoke gate now fails when all UI tests skip unless `-AllowHeadlessSkip` is explicitly passed for noninteractive verification.
- UI smoke screenshots can now be redirected with `PARTITIONPILOT_UI_SCREENSHOT_DIR`.

## PartitionPilot v0.9.13 (2026-06-30)

### Bootability Audit

- Added a Core bootability audit for restored and cloned Windows targets covering partition style, EFI/system partition presence, BCD files, and WinRE status.
- Restore and sector-clone completion now include pass/warn/fail boot audit output plus a non-destructive bcdboot/reagentc repair plan when needed.
- Added `pp boot-audit --disk N [--windows C]` for rerunning the same audit from the CLI.

## PartitionPilot v0.9.12 (2026-06-30)

### SMART Diagnostics

- Environment diagnostics now report smartctl availability, version, path, and remediation when SMART self-tests are unavailable.
- Disk Health self-test buttons are gated by disk-aware smartctl capability, including NVMe mode selection, USB SAT bridge labeling, and unsupported-device warnings.
- Added unit coverage for smartctl discovery, missing-tool diagnostics, device-mode selection, and self-test command generation.

## PartitionPilot v0.9.11 (2026-06-30)

### Image Integrity

- WIM capture/apply now uses DISM `/CheckIntegrity` and `/Verify`.
- Image capture writes a `.ppmanifest.json` sidecar with image SHA256, source-volume metadata, source file counts/bytes, and sampled source file hashes.
- Encrypted image captures rebind the sidecar manifest to the encrypted file hash while preserving the plain-image hash, and restores validate manifests before clearing the target disk.

## PartitionPilot v0.9.10 (2026-06-30)

### Release Integrity

- Added `pp release-manifest` to generate `SHA256SUMS` and `SHA256SUMS.json` for local release artifacts.
- Release manifest generation Authenticode-signs `.exe` artifacts when a signing certificate thumbprint is configured and marks unsigned outputs as `UnsignedLocalTest`.
- Update checks now surface GitHub release asset digest/manifest status, and Velopack downloads require expected checksum metadata before apply.

## PartitionPilot v0.9.9 (2026-06-30)

### Recovery

- Replaced whole-disk 512-byte-stride recovery scans with default fast mode and explicit deep mode.
- Fast recovery scans probe common legacy and 1 MiB partition boundaries while still checking filesystem boot records and superblock offsets.
- Deep recovery scans now checkpoint progress to a resume state file, support Ctrl+C cancellation from the CLI, coalesce duplicate candidates, and include scan mode plus coverage in text and JSON reports.

## PartitionPilot v0.9.8 (2026-06-30)

### Safety & Reliability

- Added a shared filesystem capability policy for create, format, resize, extend, check, and label support.
- GUI partition, tools, VHD creation, CLI plan/apply, and layout-spec paths now fail closed before invoking native disk tools for unsupported filesystems.
- Updated filesystem support dialog data and tests to cover NTFS, FAT32, exFAT, ReFS, FAT16, ext, APFS, HFS+, Linux swap, and LUKS behavior.

## PartitionPilot v0.9.7 (2026-06-29)

### Safety & Reliability

- Added VSS writer-health parsing and preflight checks before live volume image capture.
- Image capture now requires healthy VSS writers or an explicit degraded-mode confirmation before proceeding without a consistent snapshot.
- Environment diagnostics now report VSS writer health separately from provider availability.

## PartitionPilot v0.9.6 (2026-06-29)

### Safety & Reliability

- Added required pre-destruction partition snapshots for image restore, sector clone destinations, whole-disk wipe, DoD wipe, and NVMe sanitize workflows.
- Snapshot write failures now block destructive disk actions before native overwrite commands run and log the snapshot path for recovery evidence.
- Support bundles now include the newest partition snapshots first.

## PartitionPilot v0.9.5 (2026-06-28)

### Safety & Reliability

- Added stable disk identity fields from `MSFT_Disk` to disk records, CLI JSON output, partition snapshots, and operation journals.
- Added target identity text to destructive wipe, sanitize, clone, restore, format, delete, layout, and queue-apply confirmations.
- Blocked queued operations and layout specs when the saved target identity no longer matches the current disk.
- Added tests for disk identity matching, journal persistence, recovery notes, and pre-execute queue validation.

## PartitionPilot v0.9.4 (2026-06-28)

### Safety & Reliability

- Replaced whole-file encrypted image writes with a chunked `PPENC2` AES-256-GCM container that keeps memory bounded for large WIM/VHDX images.
- Authenticated each encrypted chunk with header-bound associated data and preserved legacy `PPENC1` decrypt compatibility.
- Added encryption tests for chunked round-trip, legacy decrypt, tamper detection, wrong-password failure, and cancellation.

## PartitionPilot v0.9.3 (2026-06-28)

### Safety & Reliability

- Made declarative `apply-layout` idempotent for matching disk layouts.
- Blocked destructive layout replacement by default; populated-disk mismatches now require `--replace` plus the existing destructive confirmation.
- Added layout-diff tests for no-op, create-only, blocked mismatch, and explicit replacement plans.

## PartitionPilot v0.9.2 (2026-06-28)

### Safety & Reliability

- Added fail-closed validation for declarative layout specs before DiskPart scripts are emitted.
- Rejected invalid or injection-shaped partition style, size, and drive-letter values with clear errors.
- Added layout-diff tests covering valid normalization and unsafe JSON-shaped inputs.

## PartitionPilot v0.9.1 (2026-06-27)

### Documentation & Release Hygiene

- Drained stale completed items from the active roadmap after verifying the v0.9.0 feature work is present in the codebase.
- Replaced current README CI language with local build and release artifact instructions.
- Bumped app, CLI, core library, installer, and README version strings to v0.9.1.
- Included the published `pp.exe` CLI companion in the installer payload.

## PartitionPilot v0.9.0 (2026-06-20)

### Safety & Reliability

- Added post-clone verification pass: after sector clone, source and destination are re-read and compared block-by-block. Mismatches are reported with count and duration.
- Added bad-sector rescue mode for sector clone: when enabled, read failures zero the destination block and log the offset instead of aborting. Final report lists all bad sectors with count and percentage.
- Added journal-save failure logging: OperationQueue now logs warnings when crash-recovery journal writes fail instead of silently swallowing errors.
- Enhanced BitLocker status display: shows encryption method (XTS-AES-128, AES-256, etc.), conversion state (Encrypting/Decrypting/Paused with progress), and lock status. Mid-encryption volumes are now correctly treated as protected.
- Added pre-clone target signature erasure checkbox and verify-after-clone checkbox to the Disk Cloning UI.

### Features

- Added CLI benchmark command: `pp benchmark --drive C` runs DiskSpd profiles and outputs results in text or JSON.
- Added CLI SMART history command: `pp smart-history --disk N` shows recorded SMART readings over time.
- Added CLI SMART trends command: `pp smart-trends --disk N` shows trend analysis with severity levels.
- Added CLI temperature command: `pp temperature` shows current temperatures for all physical disks with threshold warnings.

### UX

- Added filesystem support matrix dialog showing which operations each filesystem supports, accessible from the command bar.
- Added read-only hex sector viewer tab: displays raw disk sectors in hex + ASCII, with sector navigation, read-only access to any physical disk.
- Added FAT32 >32GB formatting via PowerShell Format-Volume (bypasses Windows 32GB diskpart limitation with auto-scaled cluster size).
- Added pre-clone target signature erasure: first 64KB of destination disk is zeroed before sector clone to prevent ghost filesystem detection.

### Health & Monitoring

- Added full NVMe health log: Unsafe Shutdowns, Controller Busy Time, Error Information Log Entries, Critical Warning flags (spare low, temp exceeded, reliability degraded, read-only, backup failed) via IOCTL_STORAGE_QUERY_PROPERTY.
- Added SMART self-test triggers: "Short Test" and "Extended Test" buttons on Disk Health tab invoke smartctl for both SATA and NVMe drives. Status and estimated duration displayed inline.
- Added SMART diagnostic report export: HTML report with drive info, all SMART attributes, health status, trend analysis, temperature history, and alignment audit. Opens in default browser.
- Added SSD endurance gauge: shows total bytes written vs user-configurable rated TBW with progress bar. Rated TBW persists per drive in ProgramData.
- Expanded recovery scanner to detect ext2/3/4, btrfs, XFS, HFS+/HFSX, APFS, and Linux swap signatures in addition to existing NTFS/FAT/exFAT/ReFS.

### Quality

- Added 5 tests for SectorCloneResult (report formatting, verification, bad sectors, phase display).
- Expanded BitLocker tests from 5 to 17: encryption method mapping, conversion state handling, IsProtected for mid-encryption volumes.
- Added 4 tests for NVMe Critical Warning flag bitfield parsing.
- Added pseudo-locale resource completeness CI gate test verifying all 130+ keys have pseudo-locale translations.
- Added ARM64 build target: CI now produces both x64 and ARM64 self-contained binaries with separate attestation.
- Added real-time disk I/O performance counters: toggle "Start I/O Monitor" on Disk Health tab shows live read/write MB/s, IOPS, queue depth, and latency per physical disk. Uses Windows PhysicalDisk performance counters, updates every 2 seconds.
- Added image encryption for WIM/VHDX captures: AES-256-GCM with PBKDF2-SHA256 key derivation (600K iterations). Encrypted images use `.enc` suffix. Restore auto-detects encrypted images and prompts for password.
- Added German, Spanish, and French translations (130+ resource keys each) to validate the i18n pipeline. App auto-loads matching locale via .NET satellite assemblies.
- Added declarative partition layout spec for CLI: `pp apply-layout --file layout.json --disk N` reads a JSON layout spec, computes a diff against the current disk state, and applies with `--apply`. Dry-run by default.

## PartitionPilot v0.8.0 (2026-06-19)

### Safety & Reliability

- Added operation queue journaling for crash recovery: every Apply batch writes a redacted JSON journal to ProgramData. On startup, interrupted journals are detected and shown with per-operation status. Journals auto-purge after 30 days.
- Fixed Storage Spaces membership: replaced imprecise pool assignment with proper MSFT_StoragePoolToPhysicalDisk association query. Pool health, operational status, and read-only state are now exposed.
- Added VSS-backed live volume image capture: WIM/VHDX capture creates a VSS shadow copy for point-in-time consistency, with explicit user confirmation before fallback to live capture.
 : **Correction, 2026-09-04:** this never worked on Windows 10 or 11. The snapshot was created with `vssadmin create shadow`, a verb that ships only on Windows Server, so on client Windows the call always failed and capture fell back to an inconsistent live copy behind the degraded-mode prompt. Fixed in v0.9.23, which creates shadow copies through `Win32_ShadowCopy.Create` instead.
- Added operation impact preview before Apply: confirmation dialog now shows risk summary, affected targets, and per-operation type/risk breakdown.
- Added versioned JSON schemas for persisted files: snapshot and SMART history files include schema version envelopes, v0 files still load, and corrupt files are quarantined to .corrupt.
- Fixed sector clone fail-open bug: read failures and zero-byte reads now throw with offset context. Partial writes handled correctly. Source pooled-disk guard added.

### Features

- Added CLI plan/apply automation: `pp plan create|delete|format|change-letter` with --apply flag, YES confirmation for destructive operations, and --json structured output.
- Added read-only lost-partition scanning: scans raw disk sectors for NTFS, FAT32, FAT16/12, exFAT, and ReFS filesystem signatures. CLI: `pp recovery-scan --disk N`.
- Added preflight environment diagnostics: checks elevation, .NET version, WMI providers, native tools, DiskSpd cache, and data directory. CLI: `pp diagnostics`.
- Added SMART history export, import, and retention controls: timestamped dedup import, path-redacted export, configurable retention.
- Expanded localization to 130+ resource keys with pseudo-locale (qps-ploc) for clipping testing.
- Added CycloneDX SBOM generation and full artifact provenance in CI: attests GUI EXE, CLI EXE, SBOMs, and SHA256SUMS.
- Activated WPF UI smoke tests in CI with screenshot capture and xUnit v3 runtime skip.

### Quality

- Added 76 tests for v0.7.0 services (145 -> 231 total): SMART trend analysis, sector clone validation, temperature monitor, localization keys, operation journal.

## PartitionPilot v0.7.0 (2026-06-19)

### Architecture

- Adopted .NET 10 Fluent theme with system dark/light tracking. Theme button now cycles Dark → Light → System, where System follows the OS Apps theme setting via registry change notifications. Removed ~95 lines of custom ScrollBar, RadioButton, CheckBox, and MenuItem templates now handled by the Fluent theme engine.
- Extracted PartitionPilot.Core library: all models and non-WPF services (13 models, 15 services) now live in a standalone net10.0-windows class library with no WPF dependency. Introduced IActivityLog interface to decouple core services from the WPF-bound ActivityLog.

### Features

- Added CLI companion (pp.exe) for scripted disk management. Commands: disks, partitions, volumes, smart, health, alignment, snapshot. All support --json for automation.
- Added SMART attribute history tracking with trend alerts. Records readings per device and analyzes the last 10 readings for degradation trends (reallocated sectors, NVMe media errors, wear, spare capacity, temperature). Trend alerts display in the Disk Health tab.
- Added real-time disk temperature monitoring with threshold alerts. Polls all disks every 30 seconds with Warning at 55 C and Critical at 65 C. Live temperatures and alert history display in the Disk Health tab.
- Added MFT-direct scanning for near-instant NTFS disk usage analysis via FSCTL_ENUM_USN_DATA. Automatically used on NTFS volumes with admin privileges; falls back to directory enumeration on non-NTFS or when unavailable.
- Added i18n readiness with .resx resource infrastructure. 70+ localized string keys, LocExtension markup for XAML bindings, MainWindow tab headers converted. Add Strings.{culture}.resx for translations.
- Added sector-level disk-to-disk clone. Raw sector copy with 1 MB buffer, progress reporting (rate, ETA), volume lock acquisition, triple-confirmation with BitLocker preflight, and cancel support.

### Safety & Reliability

- Preserved failed and skipped pending operations after a queue apply failure so users can review, retry, or remove the remaining work instead of losing the queue.
- Hardened DiskSpd benchmarking by verifying the downloaded ZIP and cached executable hashes, passing the required 1 GiB test-file creation argument, draining stderr, and falling back when all DiskSpd profiles fail.
- Fixed the fallback GitHub release update check to call the GitHub API endpoint instead of parsing the HTML release page.
- Redacted support-bundle activity logs and snapshots for user paths plus JSON/plain-text serial numbers before export.

### UX & Polish

- Fixed object-backed disk selectors so they show readable disk and volume labels instead of CLR type names.
- Cleared stale Disk Usage results at scan start so cancelled or failed scans do not leave old treemap data visible as if current.

## PartitionPilot v0.5.0 (2026-06-19)

### Architecture & Quality

- Added pending operations queue: partition operations (create, delete, format, resize, split, change letter) are now queued, previewed in the action rail, and executed only on Apply. Individual operations can be removed. Execution stops on first failure with a status report. This closes the #1 safety gap vs GParted/EaseUS/AOMEI.
- Expanded SMART monitoring via LibreHardwareMonitorLib 0.9.6: Disk Health tab now shows Reallocated Sectors, Pending Sectors, Power Cycles, Total Written/Read, NVMe Available Spare, NVMe Media Errors, and a full SMART attribute table. Health classification includes reallocated-sector and NVMe-spare thresholds. WMI data fills gaps.
- Replaced custom benchmark with DiskSpd-backed methodology: 8 standard profiles (SEQ1M Q1/Q8, RND4K Q1/Q32, read+write) with XML output parsing. DiskSpd auto-downloads from GitHub on first use. Falls back to built-in benchmark if unavailable.
- Synced operator docs, README, and blocked-roadmap items to reflect v0.5.0 architecture (7 tabs, pending queue, SMART expansion, DiskSpd).

## PartitionPilot v0.4.0 (2026-06-18)

### Architecture & Quality

- Integrated Velopack 1.2.0 for auto-updates with delta packages via GitHub Releases. Falls back to the existing version-check API when Velopack releases aren't published yet.
- Cached WMI scope connections per namespace (Storage, CIMV2, BitLocker) with automatic reconnect on failure, reducing 4-6 WMI connections per tab switch to at most 3.
- Deduplicated BitLocker status resolution into a shared WmiDiskService helper, removing identical copies from ToolsViewModel and DiskCloningViewModel.
- Upgraded System.Management 9.0.6 to 10.0.9 to match .NET 10 TFM.
- Added structured native-command audit records with path/profile redaction for every diskpart and PowerShell execution. Records include operation ID, command kind, target, exit code, and duration.
- Added CI release provenance with SHA256SUMS generation and GitHub artifact attestation via Sigstore.

### Safety & Reliability

- Added Administrator Protection compatibility: partition snapshots and activity logs now use ProgramData instead of %TEMP% so data persists across elevation contexts under SMAA. Elevation context detection (legacy UAC vs Administrator Protection) added to session info.
- Added Storage Spaces pool detection via MSFT_StoragePool. Pooled disks are labeled with pool name and destructive operations show pool integrity warnings.
- Expanded GPT type mapping to recognize Linux, Linux Swap, Linux Home, Linux Root, LUKS, HFS+, APFS, and LDM partitions. Destructive operations on unsupported types require stronger confirmation.
- Added DoD 5220.22-M 3-pass (zeros, ones, random) and 7-pass wipe patterns with per-pass progress and throughput reporting.
- Added mismatch-checked snapshot recovery plan export that verifies disk name/size/style against the current disk before generating recovery guidance.
- Added disk initialization workflow for RAW/unpartitioned disks (GPT partition table via Initialize-Disk).

### Features

- Added privacy-preserving support bundle export: ZIP containing redacted system info, activity log, disk summary, and up to 10 partition snapshots with serial numbers stripped.
- Added benchmark result export as JSON or text with drive metadata (letter, model, capacity, timestamp).
- Added progress rate and duration reporting for DoD wipe passes and disk usage scans.
- Removed legacy 1436-line PowerShell prototype (PartitionPilot.ps1) from the repository.

## Unreleased (pre-v0.3.0)

### Release Trust

- Fixed release metadata drift: the update checker now reads the app version from assembly metadata, the Inno installer reports v0.3.0, README uses a non-versioned screenshot path, and CI validates installer/README version consistency.
- Made NuGet restores deterministic with lock files, explicit package versions, CI locked-mode restore, and migration of the test suite to xUnit v3.

### Safety & Reliability

- Changed destructive volume operations to fail closed when exclusive volume locking cannot be acquired, including format, resize, split, delete, extend, clone restore, free-space wipe, and disk wipe flows.
- Fixed VHDX image create/restore success handling so missing mounted/source/destination drive letters now stop the operation instead of silently skipping copy work.
- Added per-disk NVMe sanitize preflight so firmware erase is available only when the selected physical disk is verified as NVMe on a supported Windows build, with the UI showing the reason when unavailable.
- Added a Windows RE guard that refuses Recovery partition delete/extend operations, records `reagentc /info`, and tells the user to use a dedicated recovery relocation workflow instead of leaving WinRE disabled.
- Hardened WMI query filters with a shared WQL string literal helper and namespace/class-aware provider diagnostics that redact local paths from failure messages.
- Routed remaining partition dialogs and code-behind prompts through `IDialogService` so validation, warnings, and destructive confirmations share one testable message surface.
- Added create-image destination preflights that block same-volume captures, missing destination folders, existing image files, unsupported extensions, and insufficient free space before DISM or DiskPart runs.
- Added BitLocker-aware preflights that block protected partition mutations until protection is suspended/unlocked and add stronger confirmations for encrypted format, delete, clone restore, Dev Drive, and wipe flows.
- Added an operation cleanup scope for temporary VHD attachments, restore image mounts, EFI access paths, and benchmark temp files so failure/cancel paths log recovery guidance and attempt cleanup consistently.
- Added a partition snapshot browser with read-only history, current-layout comparison, JSON export, and copyable non-destructive recovery guidance.
- Fixed shell version display drift by deriving the visible app version from assembly metadata instead of a hardcoded string.
- Fixed the Disk Usage results panel showing duplicate empty-state overlays before a scan.
- Improved Disk Usage feedback by preserving cancelled/failed scan summaries and selecting the first available drive after refresh.
- Hardened native disk-tool path handling by rejecting quotes/control characters instead of silently rewriting WIM/VHD paths, and validated SMART fallback device numbers before PowerShell interpolation.
- Fixed the Disk Images VHD type selector so choosing Fixed actually creates a fixed-size virtual disk instead of leaving the operation in dynamic mode.
- Hardened partition formatting and drive-letter operations by validating DiskPart allocation-unit and drive-letter inputs at the view-model command boundary.
- Corrected SSD wear health classification so low wear percentages are treated as healthy and high wear percentages near the documented limit trigger warnings or critical status.
- Fixed Secure Wipe mode state so Free space, Entire disk, and NVMe firmware erase behave as mutually exclusive choices with the correct target selector visible.
- Improved Tools refresh behavior so removed disks/volumes no longer remain selected and low-risk tools receive sensible current-volume defaults after refresh.
- Fixed Secure Wipe mode change notifications so the NVMe firmware erase option stays visually synchronized with programmatic mode changes.

## PartitionPilot v0.3.0 (2026-06-16)

### Security Hardening (P0)

- Switched PowerShell execution from `-Command` to `-EncodedCommand` (Base64 UTF-16LE), eliminating shell metacharacter injection via outer argument parsing.
- Added `EscapePowerShellString()` helper that wraps values in single quotes with proper `'` → `''` escaping. Applied to all user-influenced file paths in DiskCloningViewModel and DiskImagesViewModel.
- Expanded `SanitizeLabel()` to strip shell metacharacters (`;`, `&`, `|`, `$`, `` ` ``, `(`, `)`) in addition to quotes and newlines.
- Sanitized double-quote characters from file paths interpolated into diskpart scripts and DISM commands.
- Pinned `System.Management` to explicit version `9.0.6` (was `9.*` wildcard). Enabled `<NuGetAudit>true</NuGetAudit>` for vulnerability scanning on restore.
- Added `VolumeLockService` using `FSCTL_LOCK_VOLUME` / `FSCTL_UNLOCK_VOLUME` P/Invoke. Destructive operations (format, delete, wipe, disk clone restore) now acquire exclusive volume locks before executing.
- Updated CI workflow to restore and audit both main project and test project.

### Safety & Reliability

- Added partition table backup service. saves JSON snapshots of disk layout to `%TEMP%/PartitionPilot/backups/` before every destructive operation (delete, format, extend, split). Snapshots retained for 30 days.
- Added format confirmation dialog. format now requires explicit "ALL DATA WILL BE ERASED" confirmation after parameter selection, matching the existing delete confirmation pattern.
- Fixed concurrent `LoadPartitionsAsync` race. rapid disk selection now cancels any in-flight load via `CancellationTokenSource`, preventing overlapping collection updates and UI flicker. Same fix applied to `DiskHealthViewModel.LoadHealthDataAsync`.
- Added critical partition protection. delete and format on System, Recovery, or Boot partitions now show an extra danger confirmation warning about unbootable risk before the standard confirmation.
- Added device presets for Format dialog. Camera (FAT32/32KB), Nintendo Switch (FAT32/64KB), Raspberry Pi (FAT32), Large USB (exFAT), General NTFS. Presets auto-fill file system and allocation unit size.
- Added disk health classification badge. colored Good (green) / Warning (yellow) / Critical (red) / Unknown (gray) badge on the Disk Health tab. Thresholds: Wear ≤5% or Temp ≥65°C = Critical; Wear ≤15% or Temp ≥55°C or uncorrected errors = Warning. Tooltip shows the specific reason.
- Added empty-state guidance to Disk Usage tab with "Select a drive and click Scan" prompt.
- Added portable mode. place a `portable.txt` file next to the exe to store settings, logs, and backups alongside the executable instead of in AppData/%TEMP%.
- Enabled PublishReadyToRun for ~20-30% faster cold startup on published builds.
- Prepared for Windows 11 Administrator Protection. theme preferences now mirror to ProgramData for shared access across elevation contexts.
- Added Dev Drive (ReFS) creation in Tools tab. formats a volume as Dev Drive with `Format-Volume -DevDrive` and designates it as trusted via `fsutil devdrv trust`. Greyed out on unsupported Windows versions (requires build 22621+).
- Added NVMe firmware erase (NIST 800-88 Purge). new wipe mode using `IOCTL_STORAGE_REINITIALIZE_MEDIA` for Block Erase or Crypto Erase. Targets the drive controller directly for reliable SSD sanitization. Requires Windows 11+.
- Added squarified treemap visualization to Disk Usage tab. color-coded rectangles proportional to folder size, with click-to-select. Custom WPF control using DrawingContext for performance.

## PartitionPilot v0.2.3 (2026-06-16)

### Reference-Driven Console Polish

- Reworked the main shell into a denser disk-console layout with compact brand/command bar, session-status tiles, descriptive navigation, and a calmer bottom status strip.
- Added a global Refresh command that reloads the active workspace and auto-loads the partition workspace at startup to reduce first-run friction.
- Moved partition operations into a persistent right-side action rail with clearer selection context, safety copy, and disabled-state affordances.
- Redesigned the disk map as partition cards with accent strips, capacity text, type labels, and stronger empty-state feedback.
- Replaced the raw activity textbox with structured, filterable log entries, clear/export actions, live entry count, and table semantics.
- Cleaned user-facing placeholder dashes in partition rows and refreshed the README screenshot for the polished shell.

## PartitionPilot v0.2.2 (2026-06-16)

### Premium UX Polish

- Refined the app shell with a dark native title bar, custom PartitionPilot icon, stronger product hierarchy, and clearer status badges.
- Added semantic theme surfaces for notices, badges, empty states, disabled controls, busy panels, scrollbars, and dialog footers.
- Converted brush references to DynamicResource so dark/light theme switching applies live without requiring restart.
- Upgraded Partitions, Disk Health, Disk Usage, Disk Images, Tools, and Disk Cloning empty/loading/risk states for a calmer first-run and long-operation experience.
- Improved disk-map readability with a richer empty state, segment accessibility names, and contrast-aware segment labels.
- Standardized operation dialogs with clearer destructive notices, structured footers, and accessible field names.
- Added README screenshot artifact for the polished main window.

## PartitionPilot v0.2.1 (2026-06-16)

### Audit Fixes

- Fixed update checker using lexicographic version comparison (0.10.0 < 0.2.0 was wrong); now uses System.Version for semantic comparison.
- Fixed disk cloning crash: robocopy exit codes 1-7 are success (files copied), only >=8 is fatal. Every successful clone was throwing.
- Fixed Disk Usage "Share" column always showing zero-width bars (was using InverseBool converter on a double proportion; replaced with ProportionToWidthConverter).
- Fixed ActivityLog O(n^2) performance from string concatenation on every log call; replaced with StringBuilder.
- Fixed 11 hardcoded dark-mode hex colors in AppStyles.xaml that broke light theme (invisible list selections, unreadable column headers, dark overlay on light background). Extracted semantic theme tokens (ItemHover, ItemSelected, DropdownHighlight, NavHover, HeaderBg, Overlay, ToolbarBtn, DangerBtnBg/Fg, PrimaryBtnFg).
- Fixed NullReferenceException crash in Create Partition and Split Partition dialogs when no drive letters are available.
- Fixed DiskBarControl empty-state text using hardcoded RGB instead of MutedTextBrush theme token.
- Fixed theme toggle silently doing nothing (WPF StaticResource bindings don't re-resolve at runtime); now saves preference and informs user restart is needed.
- Added filesystem allowlist validation (NTFS/FAT32/exFAT/ReFS) to prevent injection via fs parameter in diskpart scripts.
- Added drive letter validation to resize operations.
- Removed dead code in DiskCloningViewModel (unused cmd variable).
- Added 13 new tests (version comparison, filesystem validation).

## PartitionPilot v0.2.0 (2026-06-16)

### P0 Fixes

- Fixed FindImageDriveLetter: mounted ISO/VHD images now display their assigned drive letter.
- Replaced 10 silent catch blocks in WmiDiskService with ActivityLog error messages.
- Fixed boot repair EFI partition detection: auto-detects ESP by GPT type GUID instead of hardcoding /s S:.

### P1 Architecture

- Hardened ProcessRunner: non-zero exit code always throws, diskpart stdout scanned for error patterns, PowerShell stderr ignored on success.
- Added input sanitization (SanitizeLabel, ValidateDriveLetter) for all diskpart script interpolation points.
- Extracted IDialogService interface. all 20+ MessageBox.Show calls replaced with testable dialog methods.
- Added CancellationToken support for wipe, fscheck, optimize, and benchmark operations with Cancel button in busy overlay.
- Added progress status text for long-running tools operations.
- Extracted IProcessRunner and IWmiDiskService interfaces for unit test mocking.
- Added activity log export (timestamped .log file) and auto-save on app close to %TEMP%/PartitionPilot/.
- Added xUnit test project with 20 tests covering SizeUtil, ProcessRunner sanitization, and partition enrichment.
- Added GitHub Actions CI pipeline (build + test on push/PR to main).

### P2 Features

- Added dark/light theme switching with persistent preference (default: dark).
- Added BitLocker encryption status display per volume in partition details.
- Added Disk Usage analysis tab with top-30 folder size breakdown, cancellable scan.
- Added Inno Setup installer script for professional distribution.

### P3 Features

- Added disk surface test (Repair-Volume OfflineScanAndFix) in Tools tab.
- Added startup update check against GitHub Releases API.
- Added disk cloning tab with WIM/VHDX create and restore workflows.
- Added AutomationProperties.Name for screen reader accessibility across all views.

## PartitionPilot v0.1.0 (2026-06-16)

- Refined the WPF app shell with a cohesive dark theme, stronger hierarchy, and clearer status/log areas.
- Added shared control styling for buttons, inputs, combo boxes, lists, groups, focus states, empty states, and busy overlays.
- Improved Partitions, Disk Health, Tools, Disk Images, disk map, and partition dialogs with clearer layout, microcopy, and accessibility names.
- Added mode-specific Secure Wipe targets so free-space wipe selects a volume and full-disk wipe selects a physical disk.
- Added partition right-click context actions and fixed row selection before context commands run.
- Fixed benchmark random-read handling to require exact reads.
- Added repository hygiene, README, MIT license, and version metadata.

## Roadmap archive. 2026-08-10. ROADMAP.md

<details>
<summary>Original roadmap snapshot</summary>

```markdown
# PartitionPilot Roadmap

- [ ] P1. Hex viewer uses hardcoded 512-byte sector size for LBA offset
  Why: 4Kn drives use 4096-byte logical sectors; LBA-to-byte offset is wrong past LBA 0
  Where: src/PartitionPilot/ViewModels/HexViewerViewModel.cs

- [ ] P1. SmartQueryService uses array index instead of disk number for LHM device lookup
  Why: LibreHardwareMonitor enumeration order may not match Windows disk numbering
  Where: src/PartitionPilot.Core/Services/SmartQueryService.cs

- [ ] P2. DiskHealthViewModel perf-counter and temperature events fire on thread pool
  Why: DiskPerfCounterService.Updated and TemperatureMonitorService events not marshaled to UI
  Where: src/PartitionPilot.Core/Services/DiskPerfCounterService.cs, TemperatureMonitorService.cs

- [ ] P2. PartitionsViewModel IsBusy race between LoadDisksAsync and LoadPartitionsAsync
  Why: Disk refresh sets IsBusy=false while partition loading is still in progress
  Where: src/PartitionPilot/ViewModels/PartitionsViewModel.cs

- [ ] P2. SmartHistoryService HTML report does not HTML-encode interpolated values
  Why: Disk model names or attribute names with HTML metacharacters produce malformed HTML
  Where: src/PartitionPilot.Core/Services/SmartHistoryService.cs

- [ ] P2. exFAT recovery scanner uses hardcoded 512-byte sector size
  Why: exFAT VolumeLength field's sector size comes from BytesPerSectorShift, not always 512
  Where: src/PartitionPilot.Core/Services/PartitionRecoveryScanner.cs

- [ ] P2. MftScanner.EnumerateMft lacks record-length bounds validation
  Why: USN_RECORD fields read up to offset+58 without checking recordLength >= 60
  Where: src/PartitionPilot.Core/Services/MftScanner.cs

- [ ] P3. Password prompt dialog in DiskCloningViewModel ignores theme
  Why: Inline Window construction doesn't apply DialogWindow style or theme resources
  Where: src/PartitionPilot/ViewModels/DiskCloningViewModel.cs

- [ ] P3. ConfirmWorkflowPrompts and VerifyDiskIdentityBeforeExecuteAsync duplicated
  Why: Identical methods in ToolsViewModel and DiskCloningViewModel should be shared
  Where: src/PartitionPilot/ViewModels/ToolsViewModel.cs, DiskCloningViewModel.cs

- [ ] P3. ThemeService.SystemEvents handler never unsubscribed
  Why: Can fire on background thread after dispatcher shutdown during app exit
  Where: src/PartitionPilot/Services/ThemeService.cs

- [ ] P3. DiskHealthViewModel event subscriptions never unsubscribed
  Why: _tempMonitor and _perfCounters never stopped/disposed on window close
  Where: src/PartitionPilot/ViewModels/DiskHealthViewModel.cs

- [ ] P3. boot-audit exit code 1 (Warning) conflicts with error convention
  Why: Scripts checking $LASTEXITCODE -ne 0 treat warnings as hard failures
  Where: src/PartitionPilot.Cli/Program.cs
```

</details>
