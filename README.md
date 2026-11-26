<p align="center"><img src="assets/overbyte.svg" width="128" height="128" alt="OverByte icon"></p>

# OverByte

A fast, from-scratch reimplementation inspired by OverDisk by Elias Fotinis: a multi-core radial disk-usage explorer for Windows.

> OverByte is an independent project. It is not affiliated with, endorsed by, or derived from the code of OverDisk or its author. "OverDisk" is the name of Elias Fotinis's original software and is used here only to credit the inspiration.

## Features

- **Fast parallel scanning.** Every core takes part, using raw Win32 directory enumeration. It handles long paths, and junctions are skipped rather than followed.
- **Interactive sunburst chart.** Click to zoom, click the centre to go up, use the breadcrumb trail, and hover for details. Colour the chart by folder or by file type.
- **Side panel** with three tabs:
  - **Contents:** the current folder's items.
  - **Files:** the largest files anywhere below it.
  - **Folders** (pro mode): the folders holding the most data directly, plus a file-type breakdown.
- **Pro mode** adds:
  - Extra details: estimated size on disk (cloud-only placeholders count as 0), the folder's own direct contents, average file size, attributes, created/accessed dates and owner.
  - A sortable table view of every field.
  - Export to **CSV, TSV, JSON, XML** or a standalone **HTML report** with the chart embedded. Exports can be filtered by depth, minimum size, and folders-only.

## Download

Get the latest `OverByte-x.y.z-win-x64.zip` from the [Releases page](../../releases/latest), extract it and run `OverByte.exe`. It's a single self-contained file: no installer and no .NET runtime needed. Windows 10/11, x64.

Builds aren't code-signed, so the first time you run it Windows SmartScreen may show **"Windows protected your PC"**. Click **More info → Run anyway**. Each release includes a `.sha256` checksum, and every release is built from this repository's source by [GitHub Actions](.github/workflows/build.yml).

## Build & run

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download) on Windows 10/11.

```powershell
dotnet build -c Release
.\src\OverByte\bin\Release\net10.0-windows\OverByte.exe            # pick a drive in the UI
.\src\OverByte\bin\Release\net10.0-windows\OverByte.exe "D:\Data"  # scan a folder on launch
```

To produce the same single-file exe that releases ship:

```powershell
dotnet publish src\OverByte -c Release -p:PublishProfile=win-x64 -o publish
```

### Releasing

Every push to `main` is built by CI. Pushing a version tag also publishes a GitHub Release with the zipped exe and its checksum:

```powershell
git tag v0.1.0
git push origin v0.1.0
```

The icon is generated from code in [tools/IconGen](tools/IconGen/Program.cs). This produces `assets/overbyte.svg`, `assets/overbyte-256.png` and `src/OverByte/OverByte.ico`. After changing it, run `dotnet run --project tools\IconGen`.

## Using it

| Action | How |
|---|---|
| Zoom into a folder | Click its segment (or its row in the side list / table) |
| Go up | Click the centre disc · Backspace · Alt+← · mouse Back button · breadcrumb |
| Open / show in Explorer / copy path / rescan or export a subfolder | Right-click a segment or row |
| Rescan / stop | F5 / Esc |
| Pro mode · chart / table view · export | Toolbar **Pro** toggle · Ctrl+1 / Ctrl+2 · Ctrl+E |
| Colour by folder or file type, ring depth, scan threads | Toolbar |

Preferences are stored in `%AppData%\OverByte\settings.json`.

## Where the cores go

| Stage | Parallelism | Code |
|---|---|---|
| Directory scan | N worker threads on a work-stealing pool (`ConcurrentBag` + semaphore); raw `FindFirstFileExW` with `FindExInfoBasic` + `FIND_FIRST_EX_LARGE_FETCH` and `\\?\` long paths | [ParallelScanner.cs](src/OverByte/Core/ParallelScanner.cs) |
| Size aggregation & sorting | Bottom-up during the scan: each directory has a pending counter; whichever thread finishes its last subdirectory totals and sorts it, then signals the parent. No second pass. | same |
| Sunburst layout | Breadth-first to a frontier of ~6 subtrees per core, then `Parallel.For` per subtree; rings stitched in angular order | [SunburstLayout.cs](src/OverByte/Core/SunburstLayout.cs) |
| Rasterisation | Custom polar rasteriser, `Parallel.For` over rows, adaptive 3×3 anti-aliasing on edge pixels only; frozen bitmap built off the UI thread | [SunburstRasterizer.cs](src/OverByte/Core/SunburstRasterizer.cs) |
| Type breakdown, largest files, heaviest folders | Frontier split + `Parallel.ForEach` with thread-local accumulators / top-N heaps | [SubtreeStats.cs](src/OverByte/Core/SubtreeStats.cs) |
| Table view | Rows built with PLINQ; sorting via PLINQ's parallel sort, off the UI thread | [MainWindow.xaml.cs](src/OverByte/MainWindow.xaml.cs) |
| Export | Tree cut into balanced chunks; workers serialise and UTF-8 encode windows of chunks into pooled buffers while the previous window is written, in order | [TreeExporter.cs](src/OverByte/Core/TreeExporter.cs) |
| UI thread | Only blits the finished bitmap, draws labels, the hover outline and lists. All renders are cancellable and versioned. | [SunburstChart.cs](src/OverByte/Controls/SunburstChart.cs) |

Server GC is enabled so allocation-heavy scan threads each get their own heap.

## Benchmark harness

```powershell
dotnet run -c Release --project bench\OverByte.Bench -- "C:\Users\me" 1,2,4,8,16,32 --baseline
```

The harness does the following:

- Scans with each thread count.
- Checks that the aggregated tree matches the live counters.
- Compares against .NET's single-threaded enumerator.
- Times layout, rasterisation and stats.

Optional environment variables:

- `OVERBYTE_BMP=out.bmp` saves a rendered frame.
- `OVERBYTE_EXPORT_DIR=<dir>` exports every format, parses each file back and checks row counts and totals.

Reference run (16 logical cores, NVMe, warm cache, 1.3 M files / 347 k folders / 211 GB):

| threads | 1 | 2 | 4 | 8 | 16 | 32 | .NET baseline |
|---|---|---|---|---|---|---|---|
| time | 25.7 s | 14.1 s | 7.9 s | 4.7 s | 4.0 s | 3.9 s | 22.8 s |

- **Render at 1200×900:** about 0.4 ms for layout and 12–20 ms for rasterisation.
- **Export of 1.65 M rows (330–380 MB):** about 1 s per format once warmed up.

## Known limitations

- **Sizes:** sizes are logical. Size on disk is an estimate made by rounding up to the cluster size, so it ignores NTFS compression, sparse files and small files stored inside the MFT.
- **Hard links:** a hard-linked file (for example in `WinSxS`) is counted once per link.
- **Shortcut folders:** junctions and directory symlinks are skipped, not followed.
- **Unreadable folders:** folders you can't read are counted and reported. Run as administrator to include them.

## License

[MIT](LICENSE)
