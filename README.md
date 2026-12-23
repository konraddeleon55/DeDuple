# DeDuple

A fast, lightweight WPF desktop application on .NET 10 for Windows that scans one or more folders (with optional subfolder recursion) to find **exact** and **visually similar** duplicate images.

## Features

- **Multi-folder scanning & drag-and-drop**: Add multiple folders with the native folder picker or drop folders directly onto the window. Overlapping folders are automatically deduplicated so a file is never reported as a duplicate of itself.
- **Recursive subfolder search**: Toggle **Include subfolders** on or off per scan.
- **Two duplicate detection modes**:
  - **Exact match (SHA-256)**: Fast 3-stage pipeline (file size → partial 64 KB head/tail hash → full SHA-256 hash).
  - **Visually similar (dHash)**: Finds resized, re-encoded, or slightly modified copies using a 64-bit perceptual difference hash with luminance and aspect-ratio safeguards, plus an adjustable tolerance slider.
- **Supported image formats**: `.jpg`, `.jpeg`, `.png`, `.bmp`, `.gif`, `.tif`, `.tiff`, `.webp`, `.ico`, `.jfif`, `.wdp`, `.hdp`, `.jxr`.
- **Non-locking previews & side-by-side comparison**: Inspect thumbnails and high-resolution previews without holding file locks on disk, toggle **Compare w/ 1st** to compare images side by side, and view resolution, size, timestamps, folder path, and SHA-256.
- **Safe cleanup & organization**:
  - Live **Original** (highest resolution / largest file size, respecting manual checkboxes) and **For deletion** badges inside each duplicate group.
  - **Move to Originals & For deletion...** lets you pick a destination folder (defaulting to the first scanned folder) and moves originals to `Originals` and duplicates to `For deletion` without overwriting existing filenames.
  - Auto-select helpers (**Keep Oldest**, **Keep Newest**, **Keep Largest**), warnings when all copies in a group are checked, and **Move to Recycle Bin** (via native Windows `SHFileOperationW`) or **Delete Permanently**.
- **No external runtime dependencies**: Built purely with WPF and the .NET 10 base class library.

## Requirements

- Windows 10/11
- .NET 10 SDK (or .NET 10 Windows Desktop Runtime to run the built executable)

## Build, Run & Test

```powershell
# Build the solution
dotnet build DeDuple.sln -c Release

# Run unit tests
dotnet test DeDuple.sln -c Release

# Launch the app
dotnet run --project src\DeDuple\DeDuple.csproj -c Release
```
