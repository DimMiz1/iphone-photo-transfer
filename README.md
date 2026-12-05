# iPhone Photo Transfer

A one-click Windows app that copies your **older** iPhone photos and videos to a PC over USB. You choose a date: everything taken **before** it is copied, checked, and split into folders that fit on a **16 GB USB stick**. Newer photos are never touched.

**The app never deletes anything from your iPhone.** Apple does not allow deletion over USB: the iPhone reports every file as "not deletable". The app shows you how to delete the copied photos safely on the iPhone, or on iCloud.com, after the copy is finished and verified.

## Use it (one click, nothing to install)

1. On the Windows 10/11 PC, [download iPhonePhotoTransfer.exe](https://github.com/DimMiz1/iphone-photo-transfer/releases/latest/download/iPhonePhotoTransfer.exe) and double-click it. It includes everything it needs. The EXE is unsigned, so if Windows SmartScreen appears, click **More info**, then **Run anyway**.
2. Plug in the iPhone with a USB cable, unlock it, and tap **Trust**. On the iPhone, set **Settings > Display & Brightness > Auto-Lock** to **Never** while copying, because a locked iPhone stops answering.
3. Pick the date. Photos and videos taken **before** that date are copied.
4. Pick the folder, for example on `D:\`, and click **Start**.

The app scans the iPhone in about 10 seconds and shows how many files are older than the date and their total size. It then copies them from oldest to newest. Two progress bars show the overall progress, the current file, speed, and time left. The status line shows elapsed time. If the iPhone stops answering, the status says how long it has been waiting. The PC is kept awake while the app works.

**If it stops for any reason** (cable, lock, Stop button, closing the app), click **Start** again. It continues where it left off and skips files it has already copied and verified.

A test on an iPhone with 47 GB in 14,203 files read about 35 MB/s, so about 28 GB took roughly 20–30 minutes.

## The 16 GB USB stick folders

The app saves files like this:

```
D:\...\iPhone transfer\
    Batch-001\2021-03\IMG_0001.HEIC     (each Batch folder is at most 15 GB)
    Batch-002\...
    manifest.csv                        (list of every copied file and its SHA-256)
    USB-STICK-INSTRUCTIONS.txt
    HOW-TO-FREE-IPHONE-SPACE.txt
```

Copy **one** `Batch-NNN` folder to the stick, move it to your main PC, then repeat with the next batch. 15 GB leaves room on a 16 GB stick. If a video is larger than 4 GB, format the stick as **exFAT** because FAT32 cannot hold files that large.

## Free up space on the iPhone

Delete only after the app reports **"All N files ... are copied and verified"**. Open a few copied photos and videos first. Ideally, also put a second copy on your main PC. Then click **Free up iPhone space...** for step-by-step help:

- **On the iPhone:** In Photos, tap **Select** and drag from the last old photo up to the top to select everything older. Delete them, then empty **Albums > Recently Deleted**. Space is freed only after you empty Recently Deleted.
- **On iCloud.com/photos:** This is faster if iCloud Photos is on. Click the oldest photo, then Shift-click the last old photo and delete the range.

**Warning:** If iCloud Photos is on, deleting removes the photos from iCloud and **all** your devices. The copies made by this app will then be the only ones.

A Live Photo is one item on the iPhone, but it is two files on the PC: a photo and a short video.

## What "verified" means

Each file is read from the iPhone and hashed with SHA-256 while it is saved. The saved file is then reread and hashed again. A file is marked `VERIFIED` in `manifest.csv` only if both hashes match and the size is correct. Files are saved in a temporary `.incoming` folder and moved into a Batch folder only after they pass this check. The file date on the PC is set to the date the photo was taken.

## Limits

- The app copies only what the iPhone shares over USB: the photo and video files in its camera roll, including any edit files the iPhone exposes, such as `.AAE`. Albums, favorites, and "hidden" flags are not copied.
- If **iCloud Photos > Optimize iPhone Storage** is on, some originals live only in iCloud. Those originals are not available over USB. Download them first, or use iCloud.com.
- For exact original files, set **iPhone Settings > Photos > Transfer to Mac or PC** to **Keep Originals**. With **Automatic**, the iPhone may convert some files.
- The date is the date the iPhone reports for each file. Files without a date are not copied, and the log reports how many were skipped.
- The app does not verify later copies to the USB stick or main PC.

## Build from source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows.

```powershell
dotnet build .\iPhonePhotoTransfer.csproj -c Release
dotnet run --project .\tests -c Release                 # offline tests
dotnet run --project .\tests -c Release -- --iphone     # also test a connected, unlocked iPhone (read-only)
dotnet publish .\iPhonePhotoTransfer.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=None -o .\publish
```

The single file `publish\iPhonePhotoTransfer.exe` is the app.

The app uses [MediaDevices](https://github.com/Bassman2/MediaDevices), which is MIT licensed, for Windows Portable Devices (WPD) access.
