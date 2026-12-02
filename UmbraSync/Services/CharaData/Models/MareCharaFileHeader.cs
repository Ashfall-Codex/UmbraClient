using UmbraSync.Utils;

namespace UmbraSync.Services.CharaData.Models;

public record MareCharaFileHeader(byte Version, MareCharaFileData CharaFileData)
{
    public static readonly byte CurrentVersion = 1;

    public byte Version { get; set; } = Version;
    public MareCharaFileData CharaFileData { get; set; } = CharaFileData;
    public string FilePath { get; private set; } = string.Empty;
    public int RejectedPathCount { get; private set; }

    public void WriteToStream(BinaryWriter writer)
    {
        writer.Write('M');
        writer.Write('C');
        writer.Write('D');
        writer.Write('F');
        writer.Write(Version);
        var charaFileDataArray = CharaFileData.ToByteArray();
        writer.Write(charaFileDataArray.Length);
        writer.Write(charaFileDataArray);
    }

    public static MareCharaFileHeader? FromBinaryReader(string path, BinaryReader reader)
    {
        McdfLimits.CheckChunks(path);
        var chars = new string(reader.ReadChars(4));
        if (!string.Equals(chars, "MCDF", StringComparison.Ordinal)) throw new InvalidDataException("Not a Mare Chara File");

        MareCharaFileHeader? decoded = null;

        var version = reader.ReadByte();
        if (version == 1)
        {
            long budget = McdfLimits.Budget(new FileInfo(path).Length);
            var dataLength = McdfLimits.CheckHeaderLength(reader.ReadInt32(), budget);
            var data = MareCharaFileData.FromByteArray(reader.ReadBytes(dataLength))
                ?? throw new InvalidDataException("MCDF header is empty");

            decoded = new(version, data)
            {
                FilePath = path,
                RejectedPathCount = Sanitize(data, budget),
            };
        }

        return decoded;
    }

    public static void AdvanceReaderToData(BinaryReader reader)
    {
        reader.ReadChars(4);
        var version = reader.ReadByte();
        if (version == 1)
        {
            var length = McdfLimits.CheckHeaderLength(reader.ReadInt32());
            _ = reader.ReadBytes(length);
        }
    }

    private static int Sanitize(MareCharaFileData data, long budget)
    {
        int rejected = 0;
        long total = 0;
        List<MareCharaFileData.FileData> files = [];
        foreach (var file in data.Files ?? [])
        {
            if (file == null)
                throw new InvalidDataException("MCDF file entry is missing");

            total += McdfLimits.CheckFileLength(file.Length, budget);
            if (total > budget)
                throw new InvalidDataException("MCDF declares more data than it contains");

            string[] declared = [.. (file.GamePaths ?? [])];
            string[] safe = GamePathPolicy.SafeGamePaths(declared);
            rejected += declared.Length - safe.Length;
            files.Add(file with { GamePaths = safe, Hash = file.Hash ?? string.Empty });
        }

        List<MareCharaFileData.FileSwap> swaps = [];
        foreach (var swap in data.FileSwaps ?? [])
        {
            if (swap == null)
                continue;

            string[] declared = [.. (swap.GamePaths ?? [])];
            string[] safe = GamePathPolicy.IsSafeGamePath(swap.FileSwapPath) ? GamePathPolicy.SafeGamePaths(declared) : [];
            rejected += declared.Length - safe.Length;
            if (safe.Length > 0)
                swaps.Add(swap with { GamePaths = safe });
        }

        data.Files = files;
        data.FileSwaps = swaps;
        return rejected;
    }
}