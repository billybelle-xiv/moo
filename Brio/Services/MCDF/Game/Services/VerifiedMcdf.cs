using Brio.MCDF.API.Data;
using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Legacy;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.MCDF.Game.Services;

/// <summary>Bounded-memory archive I/O. Only a fully re-read and verified file is published.</summary>
internal static class VerifiedMcdf
{
    private static readonly SemaphoreSlim Disk = new(1, 1);

    internal static async Task<T> OnWorker<T>(Func<T> work)
    {
        await Disk.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(work).ConfigureAwait(false); }
        finally { Disk.Release(); }
    }

    internal static void Write(string path, MareCharaFileData data, Func<string, string?> resolve, Action? verifying, bool overwrite = true)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using(var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using(var writer = new BinaryWriter(file))
            {
                // The legacy encoder allocates a fresh output array per block. Keep
                // both buffers below the large-object threshold and reuse them for
                // all files. The stock legacy decoder checks the entire result below.
                var raw = new byte[65536];
                var encoded = new byte[raw.Length];
                void Append(Stream input)
                {
                    var total = input.Length;
                    while(input.Position < total)
                    {
                        int size = (int)Math.Min(raw.Length, total - input.Position);
                        input.ReadExactly(raw, 0, size);
                        int length = LZ4Codec.Encode(raw, 0, size, encoded, 0, size, LZ4Level.L00_FAST);
                        bool compressed = length > 0 && length < size;
                        // Legacy LZ4 framing uses 7-bit integers. Bit 0 adds
                        // the compressed byte count. Use fast mode for background saves.
                        writer.Write7BitEncodedInt(compressed ? 1 : 0);
                        writer.Write7BitEncodedInt(size);
                        if(compressed) writer.Write7BitEncodedInt(length);
                        writer.Write(compressed ? encoded : raw, 0, compressed ? length : size);
                    }
                }

                using var header = new MemoryStream();
                using(var body = new BinaryWriter(header, System.Text.Encoding.UTF8, leaveOpen: true))
                    new MareCharaFileHeader(MareCharaFileHeader.CurrentVersion, data).WriteToStream(body);
                header.Position = 0;
                Append(header);
                foreach(var entry in data.Files)
                {
                    var source = resolve(entry.Hash) ?? throw new FileNotFoundException($"Missing MCDF file {entry.Hash}");
                    using var input = File.OpenRead(source);
                    if(input.Length != entry.Length || entry.Length <= 0)
                        throw new InvalidDataException($"Size changed for {entry.GamePaths.FirstOrDefault()}");
                    Append(input);
                }
            }

            verifying?.Invoke();
            using(var file = File.OpenRead(temp))
            using(var zip = new LZ4Stream(file, LZ4StreamMode.Decompress))
            using(var reader = new BinaryReader(zip))
            {
                var header = MareCharaFileHeader.FromBinaryReader(temp, reader);
                if(header == null || !data.ToByteArray().AsSpan().SequenceEqual(header.CharaFileData.ToByteArray()))
                    throw new InvalidDataException("The MCDF manifest changed during export.");
                ReadPayload(zip, header.CharaFileData);
            }
            File.Move(temp, path, overwrite);
        }
        finally
        {
            if(File.Exists(temp)) File.Delete(temp);
        }
    }

    // Load and verification use the same reader. Never use untrusted hash text as
    // a filename until the format has been validated.
    internal static void ReadPayload(Stream input, MareCharaFileData data, Func<FileData, Stream>? extract = null)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Register(IEnumerable<string> names, string target)
        {
            if(!names.Any() || string.IsNullOrWhiteSpace(target))
                throw new InvalidDataException("Empty MCDF mapping.");
            foreach(var name in names)
            {
                if(string.IsNullOrWhiteSpace(name) || (paths.TryGetValue(name, out var previous)
                    && !string.Equals(previous, target, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"Invalid or conflicting MCDF path {name}");
                paths[name] = target;
            }
        }

        try
        {
            foreach(var swap in data.FileSwaps)
                Register(swap.GamePaths, swap.FileSwapPath);
            foreach(var item in data.Files)
            {
                if(item.Length <= 0 || item.Hash.Length is not (40 or 64) || !item.Hash.All(Uri.IsHexDigit))
                    throw new InvalidDataException($"Invalid size or hash for {item.GamePaths.FirstOrDefault()}");
                Register(item.GamePaths, item.Hash);
                using var output = extract?.Invoke(item);
                using var sha = item.Hash.Length == 40 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
                using var blake = Blake3.Hasher.New();
                for(int left = item.Length; left > 0;)
                {
                    int count = Math.Min(left, buffer.Length);
                    input.ReadExactly(buffer, 0, count);
                    if(sha != null) sha.AppendData(buffer, 0, count);
                    else blake.Update(buffer.AsSpan(0, count));
                    output?.Write(buffer, 0, count);
                    left -= count;
                }
                var actual = sha != null ? Convert.ToHexString(sha.GetHashAndReset()) : blake.Finalize().ToString();
                if(!actual.Equals(item.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Hash mismatch for {item.GamePaths.FirstOrDefault()}");
            }
            if(input.ReadByte() != -1)
                throw new InvalidDataException("Unexpected data after the last MCDF file.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
