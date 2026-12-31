// Designed & Programmed By Theseus_Xiusi
using System;
using System.IO;
using NVorbis;

namespace MCDesktop
{
    /// <summary>
    /// 已解码的音频数据（交错 16 位 PCM，输出格式固定）。
    /// </summary>
    public sealed class DecodedSound
    {
        /// <summary>交错存放的采样：L R L R ...</summary>
        public short[] Samples;
        public int Channels;
        public int SampleRate;

        public long ByteCount => (long)Samples.Length * sizeof(short);
    }

    /// <summary>
    /// 源文件的原始解码结果（仍是文件自身的采样率/声道数），可跨 pitch 复用。
    /// </summary>
    public sealed class RawSound
    {
        public float[] Samples;
        public int Channels;
        public int SampleRate;

        public long ByteCount => (long)Samples.Length * sizeof(float);
    }

    /// <summary>
    /// 用 NVorbis 解码 OGG，并统一重采样成 44.1kHz / 立体声 / 16 位。
    /// 播放端因此只需要支持一种格式；pitch 变化只是把同一份解码结果按不同速度重采样一次。
    /// 源文件、解码结果都不缓存像素/秒之类与显示相关的量，全部是音频自身的单位。
    /// </summary>
    public static class SoundDecoder
    {
        public const int OutputSampleRate = 44100;
        public const int OutputChannels = 2;

        /// <summary>
        /// 解码并统一格式。文件不存在、不是 OGG、解码失败都返回 null（调用方按“无音效”处理）。
        /// </summary>
        public static DecodedSound Decode(string path, float speed = 1f, float gain = 1f)
        {
            RawSound raw = DecodeRaw(path);
            return raw == null
                ? null
                : ConvertToOutput(raw.Samples, raw.Channels, raw.SampleRate, speed, gain);
        }

        /// <summary>
        /// 只解码、不做格式转换。结果可缓存后按不同 pitch 反复重采样。
        /// </summary>
        public static RawSound DecodeRaw(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;

            float[] interleaved;
            int channels, sampleRate;

            try
            {
                using var reader = new VorbisReader(path);
                channels = Math.Max(1, reader.Channels);
                sampleRate = Math.Max(1, reader.SampleRate);

                // TotalSamples 是每声道帧数；个别流可能报 0，那就从 64KB 起按需翻倍
                long total = reader.TotalSamples;
                int capacity = total > 0 && total < int.MaxValue / 8
                    ? (int)(total * channels)
                    : 1 << 16;

                var buffer = new float[Math.Max(capacity, 1 << 12)];
                int written = 0;

                while (true)
                {
                    if (written == buffer.Length)
                        Array.Resize(ref buffer, buffer.Length * 2);

                    int read = reader.ReadSamples(buffer, written, buffer.Length - written);
                    if (read <= 0) break;
                    written += read;
                }

                if (written == 0) return null;
                if (written != buffer.Length) Array.Resize(ref buffer, written);
                interleaved = buffer;
            }
            catch (Exception ex)
            {
                Logger.Info("Audio", $"decode failed '{Path.GetFileName(path)}': {ex.Message}");
                return null;
            }

            return new RawSound
            {
                Samples = interleaved,
                Channels = channels,
                SampleRate = sampleRate,
            };
        }

        /// <summary>
        /// 源采样 → 输出格式。speed &gt; 1 时输出更短、音调更高（同 Minecraft 的 pitch 语义）；
        /// gain 是增益（sounds.json 条目的 volume），乘到采样幅值上，超过 1 的部分在 ToInt16 里夹住。
        /// </summary>
        public static DecodedSound ConvertToOutput(
            float[] interleaved, int sourceChannels, int sourceRate, float speed,
            float gain = 1f)
        {
            if (interleaved == null || interleaved.Length == 0) return null;
            if (sourceChannels <= 0 || sourceRate <= 0) return null;
            if (speed <= 0f) speed = 1f;
            if (gain < 0f) gain = 0f;

            int sourceFrames = interleaved.Length / sourceChannels;
            if (sourceFrames <= 0) return null;

            // 每个输出帧在源数据上前进的帧数：采样率折算 × pitch
            double step = (double)speed * sourceRate / OutputSampleRate;
            int outputFrames = (int)(sourceFrames / step);
            if (outputFrames <= 0) return null;

            var samples = new short[outputFrames * OutputChannels];

            for (int i = 0; i < outputFrames; i++)
            {
                double position = i * step;
                int index0 = (int)position;
                if (index0 >= sourceFrames) index0 = sourceFrames - 1;
                int index1 = index0 + 1 < sourceFrames ? index0 + 1 : index0;
                float fraction = (float)(position - index0);

                for (int channel = 0; channel < OutputChannels; channel++)
                {
                    // 单声道源复制到左右；多声道源只取前两路
                    int sourceChannel = channel < sourceChannels ? channel : sourceChannels - 1;
                    float value = interleaved[index0 * sourceChannels + sourceChannel] * (1f - fraction)
                                + interleaved[index1 * sourceChannels + sourceChannel] * fraction;
                    samples[i * OutputChannels + channel] = ToInt16(value * gain);
                }
            }

            return new DecodedSound
            {
                Samples = samples,
                Channels = OutputChannels,
                SampleRate = OutputSampleRate,
            };
        }

        private static short ToInt16(float value)
        {
            int scaled = (int)(value * 32767f);
            if (scaled > short.MaxValue) scaled = short.MaxValue;
            if (scaled < short.MinValue) scaled = short.MinValue;
            return (short)scaled;
        }
    }
}
