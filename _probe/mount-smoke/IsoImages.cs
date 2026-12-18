using System;
using System.IO;
using System.Text;

namespace ArchiveMounter.Smoke
{
    /// <summary>
    /// 冒烟测试用的最小 ISO9660 生成器。7-Zip 没有 ISO 写入器（`a -tiso` 报未实现），
    /// 只能用代码铺扇区。7-Zip 的 Iso handler 会按 PVD 声明遍历整盘，任何声明尺寸与
    /// 实际长度不符都会直接 "Cannot open the file as archive"，因此这里逐字节按 ECMA-119 构造。
    /// </summary>
    internal static class IsoImages
    {
        private const int SectorSize = 2048;

        public static bool CreateMinimal(string path, string volumeId, string fileName, string content)
        {
            try
            {
                byte[] fileData = Encoding.ASCII.GetBytes(content);
                const int pvdLba = 16;
                const int termLba = 17;
                const int pathTableLba = 18;
                const int rootLba = 20;
                const int fileLba = 21;
                int fileSectors = Math.Max(1, (fileData.Length + SectorSize - 1) / SectorSize);
                int totalSectors = Math.Max(23, fileLba + fileSectors + 1);

                byte[] image = new byte[totalSectors * SectorSize];

                // ---- Volume Descriptor Set：16 PVD，17 终结符 ----
                int pvd = pvdLba * SectorSize;
                image[pvd] = 1;                       // volume descriptor type = primary
                Ascii(image, pvd + 1, "CD001", 5);
                image[pvd + 6] = 1;                   // version
                image[pvd + 7] = 0;                   // unused
                Pad(image, pvd + 8, "AMTEST", 32);    // system identifier
                Pad(image, pvd + 40, volumeId ?? "AMTEST", 32);  // volume identifier
                Both32(image, pvd + 80, (uint)totalSectors);     // volume space size（扇区数）
                Both16(image, pvd + 120, 1);          // volume set size
                Both16(image, pvd + 124, 1);          // volume sequence number
                Both16(image, pvd + 128, SectorSize); // logical block size
                Both32(image, pvd + 132, 10);         // path table size（1 条根记录 10 字节）
                Lba32(image, pvd + 140, pathTableLba);   // L path table
                Lba32(image, pvd + 148, 0);              // optional L path table = 无（0 而非 0x22）
                Both32(image, pvd + 156, 0);             // M path table（可选，0 = 无）
                Both32(image, pvd + 164, 0);             // optional M path table
                // 156..189 是根目录记录本体，上面的 Both32(pvd+156/164) 会被下面覆盖，故先写 148/152 可选表
                Record(image, pvd + 156, rootLba, SectorSize, true, new byte[] { 0 });
                Pad(image, pvd + 190, volumeId ?? "AMTEST", 128);  // volume set identifier
                Pad(image, pvd + 318, "ARCHIVEMOUNTER", 128);       // publisher
                Pad(image, pvd + 446, "ARCHIVEMOUNTER", 128);       // data preparer
                Pad(image, pvd + 574, "ARCHIVEMOUNTER", 128);       // application
                Pad(image, pvd + 702, string.Empty, 37);            // copyright file identifier
                Pad(image, pvd + 739, string.Empty, 37);            // abstract file identifier
                Pad(image, pvd + 776, string.Empty, 37);            // bibliographic file identifier
                Timestamp(image, pvd + 813);
                Timestamp(image, pvd + 830);
                Timestamp(image, pvd + 847);
                Timestamp(image, pvd + 864);
                image[pvd + 881] = 1;                 // file structure version
                // 剩余 883..2047 保留为 0

                int term = termLba * SectorSize;
                image[term] = 255;                    // volume descriptor set terminator
                Ascii(image, term + 1, "CD001", 5);
                image[term + 6] = 1;

                // ---- L 路径表（根目录一条：len=1, ext_attr=0, lba, parent=1, name=\0, pad）----
                int pt = pathTableLba * SectorSize;
                image[pt] = 1;                        // length of directory identifier
                image[pt + 1] = 0;                    // extended attribute record length
                Lba32(image, pt + 2, rootLba);
                Both16(image, pt + 6, 1);             // parent directory number = 1
                image[pt + 8] = 0;                    // name = 0x00（根）
                image[pt + 9] = 0;                    // padding（记录长度必须偶数）

                // ---- 根目录内容：. + .. + 文件 ----
                int rootDir = rootLba * SectorSize;
                int off = 0;
                off += Record(image, rootDir + off, rootLba, SectorSize, true, new byte[] { 0 });
                off += Record(image, rootDir + off, rootLba, SectorSize, true, new byte[] { 1 });
                byte[] name = Encoding.ASCII.GetBytes(fileName.ToUpperInvariant());
                off += Record(image, rootDir + off, fileLba, (uint)fileData.Length, false, name);
                if (off > SectorSize) return false;

                Buffer.BlockCopy(fileData, 0, image, fileLba * SectorSize, fileData.Length);

                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(path, image);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>写一条目录记录到 buf[offset]，返回占用字节数（含填充）。</summary>
        private static int Record(byte[] buf, int offset, int lba, uint dataLength, bool isDir, byte[] name)
        {
            int nameLen = name.Length;
            int recLen = 33 + nameLen;
            if ((recLen & 1) == 1) recLen++;      // ECMA-119: 记录长度必须为偶数
            Array.Clear(buf, offset, recLen);
            buf[offset] = (byte)recLen;
            buf[offset + 1] = 0;                  // extended attribute record length
            Both32(buf, offset + 2, (uint)lba);
            Both32(buf, offset + 10, dataLength);
            // 记录日期 time zone 需为有效值（-48..52），这里用 0（UTC）
            buf[offset + 18] = 126;               // 2026 年起点（1900 起算）
            buf[offset + 19] = 1;
            buf[offset + 20] = 30;
            buf[offset + 21] = 0;
            buf[offset + 22] = 0;
            buf[offset + 23] = 0;
            buf[offset + 24] = 0;
            buf[offset + 25] = (byte)(isDir ? 0x02 : 0x00);
            buf[offset + 26] = 0;                 // unit size
            buf[offset + 27] = 0;                 // interleave gap
            Both16(buf, offset + 28, 1);          // volume sequence number
            buf[offset + 32] = (byte)nameLen;
            Buffer.BlockCopy(name, 0, buf, offset + 33, nameLen);
            return recLen;
        }

        private static void Ascii(byte[] buf, int offset, string s, int len)
        {
            byte[] b = Encoding.ASCII.GetBytes(s ?? string.Empty);
            Buffer.BlockCopy(b, 0, buf, offset, Math.Min(len, b.Length));
        }

        private static void Pad(byte[] buf, int offset, string s, int len)
        {
            for (int i = 0; i < len; i++) buf[offset + i] = (byte)' ';
            Ascii(buf, offset, s, len);
        }

        /// <summary>ECMA-119 7.3.3：17 字节 ASCII 时间（YYYYMMDDHHMMSS + 百分秒 + tz）。</summary>
        private static void Timestamp(byte[] buf, int offset)
        {
            for (int i = 0; i < 16; i++) buf[offset + i] = (byte)'0';
            Pad(buf, offset, "2026013000000000", 16);
            buf[offset + 16] = 0;   // GMT offset = 0
        }

        private static void Lba32(byte[] buf, int offset, int v)
        {
            buf[offset] = (byte)(v & 0xFF);
            buf[offset + 1] = (byte)((v >> 8) & 0xFF);
            buf[offset + 2] = (byte)((v >> 16) & 0xFF);
            buf[offset + 3] = (byte)((v >> 24) & 0xFF);
        }

        private static void Both16(byte[] buf, int offset, ushort v)
        {
            buf[offset] = (byte)(v & 0xFF);
            buf[offset + 1] = (byte)(v >> 8);
            buf[offset + 2] = (byte)(v >> 8);
            buf[offset + 3] = (byte)(v & 0xFF);
        }

        private static void Both32(byte[] buf, int offset, uint v)
        {
            buf[offset] = (byte)(v & 0xFF);
            buf[offset + 1] = (byte)((v >> 8) & 0xFF);
            buf[offset + 2] = (byte)((v >> 16) & 0xFF);
            buf[offset + 3] = (byte)((v >> 24) & 0xFF);
            buf[offset + 4] = (byte)((v >> 24) & 0xFF);
            buf[offset + 5] = (byte)((v >> 16) & 0xFF);
            buf[offset + 6] = (byte)((v >> 8) & 0xFF);
            buf[offset + 7] = (byte)(v & 0xFF);
        }
    }
}
