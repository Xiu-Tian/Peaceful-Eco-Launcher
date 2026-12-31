using System;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace Geode.Core
{
    // .NET Framework doesn't expose entry CRCs or check them during decompression.
    // Parse the central directory once, then validate each entry without extracting files.
    internal static class ZipIntegrity
    {
        private static readonly uint[] CrcTable = BuildCrcTable();

        internal static void Verify(Stream input, CancellationToken ct,
            long maxExpanded = 16L * 1024 * 1024 * 1024, string requiredEntry = null)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, true);
                int tailLength = (int)Math.Min(input.Length, 22 + 65535);
                input.Position = input.Length - tailLength;
                byte[] tail = reader.ReadBytes(tailLength);
                int end = tail.Length - 22;
                for (; end >= 0; end--)
                    if (BitConverter.ToUInt32(tail, end) == 0x06054b50
                        && end + 22 + BitConverter.ToUInt16(tail, end + 20) == tail.Length) break;
                if (end < 0 || BitConverter.ToUInt32(tail, end + 4) != 0)
                    throw new InvalidDataException("缺少完整的 ZIP 目录");
                long count = BitConverter.ToUInt16(tail, end + 10);
                long directorySize = BitConverter.ToUInt32(tail, end + 12);
                long start = BitConverter.ToUInt32(tail, end + 16);
                long centralEnd = input.Length - tailLength + end;
                if (count != BitConverter.ToUInt16(tail, end + 8))
                    throw new InvalidDataException("不支持分卷 ZIP");
                // ZIP64 may also be emitted for small archives. The locator sits
                // immediately before the ordinary end record.
                if (centralEnd >= 20 && (start + directorySize != centralEnd
                    || count == ushort.MaxValue || start == uint.MaxValue || directorySize == uint.MaxValue))
                {
                    input.Position = centralEnd - 20;
                    if (reader.ReadUInt32() == 0x07064b50)
                    {
                        if (reader.ReadUInt32() != 0) throw new InvalidDataException("不支持分卷 ZIP64");
                        long offset = reader.ReadInt64();
                        if (reader.ReadUInt32() != 1 || offset < 0 || offset > centralEnd - 76)
                            throw new InvalidDataException("ZIP64 目录定位信息无效");
                        input.Position = offset;
                        if (reader.ReadUInt32() != 0x06064b50 || reader.ReadInt64() != centralEnd - 32 - offset)
                            throw new InvalidDataException("ZIP64 目录不完整");
                        input.Position = offset + 16;
                        if (reader.ReadInt64() != 0) throw new InvalidDataException("不支持分卷 ZIP64");
                        count = reader.ReadInt64();
                        if (reader.ReadInt64() != count) throw new InvalidDataException("ZIP64 条目数不符");
                        directorySize = reader.ReadInt64();
                        start = reader.ReadInt64();
                        centralEnd = offset;
                    }
                }
                if (count <= 0 || count > 100000 || start < 0 || directorySize < count * 46
                    || directorySize != centralEnd - start)
                    throw new InvalidDataException("ZIP 目录不完整或条目数超限");
                input.Position = start;
                var checksums = new uint[count];
                for (int i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (input.Position + 46 > centralEnd || reader.ReadUInt32() != 0x02014b50)
                        throw new InvalidDataException("ZIP 目录条目损坏");
                    input.Position += 12;
                    checksums[i] = reader.ReadUInt32();
                    input.Position += 8;
                    int extra = reader.ReadUInt16() + reader.ReadUInt16() + reader.ReadUInt16();
                    input.Position += 12 + extra;
                }
                if (input.Position != centralEnd)
                    throw new InvalidDataException("ZIP 目录大小不符");

                input.Position = 0;
                using (var zip = new ZipArchive(input, ZipArchiveMode.Read, true))
                {
                    if (zip.Entries.Count != count) throw new InvalidDataException("ZIP 条目数不符");
                    if (requiredEntry != null && !(zip.GetEntry(requiredEntry)?.Length > 0))
                        throw new InvalidDataException("压缩包缺少必要文件：" + requiredEntry);
                    long expanded = 0;
                    var buffer = new byte[65536];
                    for (int i = 0; i < count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry = zip.Entries[i];
                        if (entry.Length > maxExpanded - expanded) throw new InvalidDataException("ZIP 解压长度超限");
                        long length = 0;
                        uint crc = uint.MaxValue;
                        using (var stream = entry.Open())
                        {
                            while (true)
                            {
                                ct.ThrowIfCancellationRequested();
                                int n = stream.Read(buffer, 0, buffer.Length);
                                if (n == 0) break;
                                length += n; expanded += n;
                                if (length > entry.Length || expanded > maxExpanded)
                                    throw new InvalidDataException("ZIP 解压长度异常");
                                for (int b = 0; b < n; b++) crc = CrcTable[(crc ^ buffer[b]) & 255] ^ (crc >> 8);
                            }
                        }
                        if (length != entry.Length || (crc ^ uint.MaxValue) != checksums[i])
                            throw new InvalidDataException("ZIP 条目未通过 CRC32 完整性校验");
                    }
                }
            }
            catch (EndOfStreamException ex) { throw new InvalidDataException("ZIP 文件被截断", ex); }
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                uint value = i;
                for (int bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xedb88320U ^ (value >> 1) : value >> 1;
                table[i] = value;
            }
            return table;
        }
    }
}
