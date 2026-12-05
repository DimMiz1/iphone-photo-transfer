# iPhone Photo Transfer

A Windows app for copying older iPhone photos and videos over USB while leaving the phone untouched. Choose a cutoff date and a destination, such as a folder on `D:\`. The app previews supported files whose **Windows-reported date taken** is before that date, then copies and checks each selected file.

**Early preview:** complete iPhone library scanning and transfer are not yet verified. Do not rely on this as your only backup.

**Important: this app never deletes anything from your iPhone.** It does not access your Apple account or upload your photos. Treat the results as an aid to a careful manual cleanup, not as proof that your entire photo library was backed up.

## Run on another Windows PC

1. Use a Windows 10 version 2004 or later, or Windows 11 PC with an x64 processor and enough free space. [Download iPhonePhotoTransfer.exe](https://github.com/DimMiz1/iphone-photo-transfer/releases/download/v0.4.0-preview/iPhonePhotoTransfer.exe) and double-click it. There is no ZIP to extract, installer, or separate .NET download. The release is unsigned; Windows may show a security warning. Only run software whose origin you trust.
2. Connect the iPhone with a data-capable USB cable. Unlock it, and tap **Trust** or **Allow** if prompted. Keep it unlocked and connected. If Windows cannot see it, follow [Apple's Windows import instructions](https://support.apple.com/120267), including installing Apple Devices if needed. Confirm the iPhone is visible in Windows File Explorer.
3. Click **Find devices**, select the iPhone, set the date, and choose a destination folder on `D:\` or another drive. The chosen date is exclusive: for example, `1 January 2025` selects dates strictly before that day.
4. Click **Preview older media**, inspect the list and warnings, then click **Copy and verify** and confirm. During discovery/scanning the moving bars show activity, alongside the current step and elapsed time. Copying shows overall file progress and the current file's copy/verification byte progress. If Windows is waiting without new progress, the status says so; device operations time out after 60 seconds. **Stop** requests safe cancellation, keeping completed copies.
5. In that folder, open `manifest.csv` and `scan-warnings.txt`, and open a representative selection of the copied photos and videos. Check failed and skipped items. Keep an additional independent backup.

If scanning times out or you press Stop, the app retains the items already found and marks the scan **INCOMPLETE**. You can copy that partial preview, but other files may be missing; it is not a complete backup. A new scan starts over and does not resume automatically. If Windows continues to stall, keep the phone unlocked, reconnect it and retry. Never delete iPhone items on the basis of an incomplete scan.

The single executable includes the app's .NET runtime and libraries; it extracts native components automatically when needed. Windows or Apple device support may still need separate setup if the PC cannot detect the iPhone. The other PC does not need the .NET SDK.

## Carry the copies on a 16 GB USB stick

Choose a destination on the **work PC's disk** with room for the entire transfer. The app creates `Batch-001`, `Batch-002`, etc., each containing **at most 15,000,000,000 bytes (15 GB) of media**. This leaves headroom on a nominal 16 GB stick for formatting overhead and the batch's manifest. Unknown-size files are assigned using their actual verified size. A single file exceeding 15 GB is reported as failed and is not split.

Copy one complete `Batch-NNN` folder to the USB stick, then to your main PC. After checking that batch on the main PC, make space on the stick for the next batch. Each batch has its own `manifest.csv`; the transfer folder also has a full manifest and `USB-INSTRUCTIONS.txt`. Keep the work-PC backup until all copies on the main PC are checked. This app does **not** verify the subsequent USB-stick/main-PC copies.

Use **exFAT** for a stick carrying videos larger than 4 GB: FAT32 cannot store those files. Check the stick has enough free space before copying; do not format a stick that contains needed data. Batches are grouped whole files, not archives; filenames have unique prefixes to avoid collisions.

## What verification means

For each completed copy, the app hashes the bytes read from the USB device, reopens the saved file, and compares its SHA-256 hash with the hash of those bytes. It also checks the length when the device reports a nonzero size. `VERIFIED` in `manifest.csv` means **the saved file matched the device stream read during that copy**. It does not prove that the device supplied an unmodified original, that the photo was correctly dated, that every library item was available, or that a Live Photo or edited item has all its components. A failed copy is not marked verified; incomplete temporary files are removed where possible.

## Safe manual deletion

1. Review the date and identity of **each** item you intend to delete in both the manifest and the iPhone Photos app. Verify that every wanted component, including Live Photo videos and edits, is present and opens correctly. File names and dates alone may not uniquely identify a Photos item. If anything is uncertain, **do not delete it**.
2. Check that the copied files and an additional independent backup are accessible. Retain all newer items. The app provides no automated deletion and cannot identify a safe deletion set for you.
3. Only when you are satisfied, explicitly select and delete the matching items in the iPhone Photos app yourself. **With iCloud Photos enabled, deletion also syncs to iCloud and your other devices.** Do not empty Recently Deleted until you are certain your backups are complete.

See [Apple's iCloud Photos guidance](https://support.apple.com/en-us/111762) for details.

## Limitations

- USB only exposes what the iPhone and Windows make available under DCIM or Internal Storage (some iPhones expose dated folders without DCIM). Albums, hidden items, edits, Live Photo pairings, and the complete library are not guaranteed. The app handles files individually, not Photos-library assets.
- The app uses `System.Photo.DateTaken` as exposed by Windows; it does not fall back to file creation or modification dates. Dates can be missing, incorrect, shifted by time zone, or unavailable for certain formats and videos. Such missing dates are skipped and counted. A scan with zero results does not mean there are no older photos.
- If iCloud Photos uses optimized storage, originals may be in iCloud rather than on the phone. Apple states that originals must be downloaded to the iPhone before importing to a PC. You may instead need Apple's iCloud for Windows or iCloud.com; this app does not download from iCloud. iPhone transfer settings may also cause format conversion.
- The app checks available stream bytes, not original camera data. Some phones, Windows versions, drivers, metadata handlers, and codecs may not expose files or dates to this app. If discovery, metadata, or transfer fails, keep the originals and use Apple's supported import/export tools.
- Keep enough free space for the copies; an interrupted transfer can leave a partial file. Check the manifest and warnings; re-running creates a separate folder rather than resuming or deduplicating.
- The batch limit applies to media bytes; check actual free space on your stick. No automatic formatting, stick clearing, or iPhone deletion occurs.

## Build from source

Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on a Windows PC, then in PowerShell:

```powershell
dotnet build .\iPhonePhotoTransfer.csproj -c Release
dotnet run --project .\iPhonePhotoTransfer.csproj -c Release
dotnet run --project .\tests\TransferTests.csproj -c Release
```

To make a portable Windows x64 executable for another PC:

```powershell
dotnet publish .\iPhonePhotoTransfer.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=None -o .\publish\single
```

Copy only `publish\single\iPhonePhotoTransfer.exe` to the other PC. Publishing restores the required .NET runtime packages from NuGet.
