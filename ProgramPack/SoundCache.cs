// Designed & Programmed By Theseus_Xiusi
using System;
using System.IO;
using System.Text;

namespace MCDesktop
{
    /// <summary>
    /// 解码结果的磁盘缓存：与原 OGG 同目录，文件名加 <see cref="Suffix"/>。
    /// 内容是标准 WAV（PCM 16 位、保留源采样率与源声道数），任何播放器都能打开检查，
    /// 同时避免每次启动都重新解一遍 OGG。源文件比缓存新时缓存作废，自动重建。
    /// 目录只读或写入失败只是放弃缓存，不影响播放。
    /// </summary>
    public static class SoundCache
    {
        public const string Suffix = ".cache.wav";

        private const int WaveHeaderSize = 44;

        public static string PathFor(string sourcePath)
            => string.IsNullOrEmpty(sourcePath) ? null : sourcePath + Suffix;

        /// <summary>缓存可用：文件存在、大小合理、且不早于源文件。</summary>
        public static bool IsCurrent(string sourcePath, string cachePath)
        {
            if (string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(cachePath))
                return false;

            try
            {
                var cache = new FileInfo(cachePath);
                if (!cache.Exists || cache.Length <= WaveHeaderSize) return false;

                var source = new FileInfo(sourcePath);
                if (!source.Exists) return false;

                return cache.LastWriteTimeUtc >= source.LastWriteTimeUtc;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>读缓存；格式不符或文件损坏返回 null（调用方应删掉它重新解码）。</summary>
        public static RawSound Read(string cachePath)
        {
            try
            {
                using var stream = new FileStream(cachePath, FileMode.Open,
                    FileAccess.Read, FileShare.Read);
                using var reader = new BinaryReader(stream);

                if (stream.Length < WaveHeaderSize) return null;
                if (ReadTag(reader) != "RIFF") return null;
                reader.ReadInt32();
                if (ReadTag(reader) != "WAVE") return null;

                int channels = 0, sampleRate = 0;
                byte[] pcm = null;

                while (stream.Position + 8 <= stream.Length)
                {
                    string id = ReadTag(reader);
                    int size = reader.ReadInt32();
                    if (size < 0 || stream.Position + size > stream.Length) break;

                    if (id == "fmt ")
                    {
                        int tag = reader.ReadUInt16();
                        channels = reader.ReadUInt16();
                        sampleRate = reader.ReadInt32();
                        reader.ReadInt32();      // 平均字节率，写入时按公式算，读取时不需要
                        reader.ReadUInt16();     // 块对齐
                        int bits = reader.ReadUInt16();

                        if (tag != 1 || bits != 16) return null;

                        int extra = size - 16;
                        if (extra > 0) stream.Seek(extra, SeekOrigin.Current);
                    }
                    else if (id == "data")
                    {
                        pcm = reader.ReadBytes(size);
                    }
                    else
                    {
                        // 未知块：跳过，块长度按偶数字节对齐
                        stream.Seek(size + (size & 1), SeekOrigin.Current);
                    }
                }

                if (pcm == null || channels <= 0 || sampleRate <= 0) return null;

                int frameBytes = channels * sizeof(short);
                if (pcm.Length < frameBytes || pcm.Length % frameBytes != 0) return null;

                int count = pcm.Length / sizeof(short);
                var samples = new float[count];
                for (int i = 0; i < count; i++)
                    samples[i] = BitConverter.ToInt16(pcm, i * sizeof(short)) / 32768f;

                return new RawSound
                {
                    Samples = samples,
                    Channels = channels,
                    SampleRate = sampleRate,
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>写缓存（先写临时文件再替换，避免半截文件被当成可用缓存）。</summary>
        public static bool Write(string cachePath, RawSound sound)
        {
            if (string.IsNullOrEmpty(cachePath)) return false;
            if (sound?.Samples == null || sound.Samples.Length == 0) return false;
            if (sound.Channels <= 0 || sound.SampleRate <= 0) return false;

            string tempPath = cachePath + ".tmp";

            try
            {
                int dataSize = sound.Samples.Length * sizeof(short);
                var bytes = new byte[dataSize];

                for (int i = 0; i < sound.Samples.Length; i++)
                {
                    int scaled = (int)(sound.Samples[i] * 32767f);
                    if (scaled > short.MaxValue) scaled = short.MaxValue;
                    if (scaled < short.MinValue) scaled = short.MinValue;
                    bytes[i * 2] = (byte)(scaled & 0xFF);
                    bytes[i * 2 + 1] = (byte)((scaled >> 8) & 0xFF);
                }

                using (var stream = new FileStream(tempPath, FileMode.Create,
                    FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(stream))
                {
                    WriteTag(writer, "RIFF");
                    writer.Write(36 + dataSize);
                    WriteTag(writer, "WAVE");

                    WriteTag(writer, "fmt ");
                    writer.Write(16);
                    writer.Write((ushort)1);                              // PCM
                    writer.Write((ushort)sound.Channels);
                    writer.Write(sound.SampleRate);
                    writer.Write(sound.SampleRate * sound.Channels * sizeof(short));
                    writer.Write((ushort)(sound.Channels * sizeof(short)));
                    writer.Write((ushort)16);

                    WriteTag(writer, "data");
                    writer.Write(dataSize);
                    writer.Write(bytes);
                }

                File.Move(tempPath, cachePath, true);
                return true;
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                return false;
            }
        }

        private static string ReadTag(BinaryReader reader)
            => Encoding.ASCII.GetString(reader.ReadBytes(4));

        private static void WriteTag(BinaryWriter writer, string tag)
            => writer.Write(Encoding.ASCII.GetBytes(tag));
    }
}
