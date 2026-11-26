namespace OverByte.Core;

public enum FileCategory
{
    Video,
    Audio,
    Image,
    Document,
    Archive,
    Code,
    Program,
    DiskImage,
    Data,
    Other,
}

public static class FileTypes
{
    private static readonly Dictionary<string, FileCategory> Map = Build();

    public static readonly IReadOnlyList<(FileCategory Category, string Label, uint Argb)> Palette = new[]
    {
        (FileCategory.Video,     "Video",              0xFFE5484Du),
        (FileCategory.Audio,     "Audio",              0xFFF76B15u),
        (FileCategory.Image,     "Images",             0xFFFFC53Du),
        (FileCategory.Document,  "Documents",          0xFF46A758u),
        (FileCategory.Archive,   "Archives",           0xFF8E4EC6u),
        (FileCategory.Code,      "Source & config",    0xFF12A594u),
        (FileCategory.Program,   "Programs & libraries", 0xFF3E63DDu),
        (FileCategory.DiskImage, "Disk & VM images",   0xFFD6409Fu),
        (FileCategory.Data,      "Data, models & logs", 0xFFA18072u),
        (FileCategory.Other,     "Other",              0xFF7C8491u),
    };

    public static FileCategory Categorise(FileNode file)
    {
        if (file.CategoryCache != 0) return (FileCategory)(file.CategoryCache - 1);
        var ext = file.Extension;
        var cat = ext.Length > 0 && Map.TryGetValue(ext, out var c) ? c : FileCategory.Other;
        file.CategoryCache = (byte)(cat + 1);
        return cat;
    }

    public static uint ColorOf(FileCategory c) => Palette[(int)c].Argb;

    public static string LabelOf(FileCategory c) => Palette[(int)c].Label;

    private static Dictionary<string, FileCategory> Build()
    {
        var d = new Dictionary<string, FileCategory>(StringComparer.OrdinalIgnoreCase);
        void Add(FileCategory c, string list)
        {
            foreach (var e in list.Split(' ', StringSplitOptions.RemoveEmptyEntries)) d[e] = c;
        }

        Add(FileCategory.Video, "mp4 mkv avi mov wmv flv webm m4v mpg mpeg ts m2ts mts vob 3gp ogv divx");
        Add(FileCategory.Audio, "mp3 wav flac aac ogg oga wma m4a opus aiff aif mid midi ape alac");
        Add(FileCategory.Image, "jpg jpeg png gif bmp tif tiff webp heic heif avif raw cr2 cr3 nef arw dng orf rw2 psd psb svg ico xcf kra exr hdr");
        Add(FileCategory.Document, "pdf doc docx docm xls xlsx xlsm ppt pptx odt ods odp rtf txt md epub mobi csv tex pages key numbers one");
        Add(FileCategory.Archive, "zip rar 7z tar gz tgz bz2 xz zst lz lzma cab arj z jar war nupkg whl apk");
        Add(FileCategory.Code, "cs c cpp cc cxx h hpp hxx js mjs cjs ts tsx jsx py pyc java kt go rs rb php swift m mm scala lua pl sh ps1 psm1 bat cmd sql json xml yaml yml toml ini cfg conf html htm css scss less vue svelte xaml csproj sln props targets gradle make cmake ipynb");
        Add(FileCategory.Program, "exe dll sys msi msix msp appx appxbundle so dylib lib a obj o pdb ocx cpl drv efi mui winmd node pyd");
        Add(FileCategory.DiskImage, "iso img vhd vhdx vmdk vdi qcow2 wim esd swm dmg avhdx vmem vmsn vmss hiberfil");
        Add(FileCategory.Data, "log tmp temp dat db sqlite sqlite3 db-wal db-shm mdf ldf ndf bak old etl evtx dmp mdmp cache idx pak bin blob edb chk jrs ost pst sdf ldb gguf ggml safetensors ckpt pt pth onnx h5 tflite npy npz parquet arrow");
        return d;
    }
}
