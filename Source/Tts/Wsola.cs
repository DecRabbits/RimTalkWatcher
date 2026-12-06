using System;

namespace RimTalkWatcher.Tts
{
    /// <summary>
    /// WSOLA 时域变速（不变音高/声线）：波形相似性搜索 + 50% 重叠相加。
    /// 用途：云端克隆音色的加速——服务端 rate 参数会漂移声线（2026-11-09 实测定案），
    /// 本地拉伸只压缩时间线，音高与音色特征保持。播放期调用，20s 音频耗时 <0.5s。
    /// 输入/输出均为交错 PCM 16-bit，多声道共用同一套对齐点（声道不会错位）。
    /// </summary>
    public static class Wsola
    {
        public static byte[] Stretch(byte[] pcm16, int channels, int sampleRate, double tempo)
        {
            if (pcm16 == null || pcm16.Length == 0 || channels <= 0 || sampleRate <= 0) return pcm16;
            if (tempo > 0.98 && tempo < 1.02) return pcm16;
            tempo = Clamp(tempo, 0.7, 1.35);

            int frames = pcm16.Length / 2 / channels;
            if (frames < sampleRate / 2) return pcm16; // 短于 0.5s 不折腾

            // 逐声道转 float
            float[][] x = new float[channels][];
            for (int c = 0; c < channels; c++)
            {
                x[c] = new float[frames];
                for (int i = 0; i < frames; i++)
                {
                    int idx = (i * channels + c) * 2;
                    x[c][i] = ((short)(pcm16[idx] | (pcm16[idx + 1] << 8))) / 32768f;
                }
            }

            int fLen = sampleRate * 4 / 100;        // 帧长 40ms
            int hs = fLen / 2;                      // 合成步长（50% 重叠）
            int ha = (int)Math.Round(hs * tempo);   // 分析步长（>1 跳得多=变快）
            int search = sampleRate / 100;          // 相似性搜索半径 10ms
            float[] win = new float[fLen];
            for (int i = 0; i < fLen; i++)
                win[i] = 0.5f * (1f - (float)Math.Cos(2.0 * Math.PI * i / (fLen - 1)));

            int outFrames = (int)(frames / tempo) + fLen;
            float[][] y = new float[channels][];
            for (int c = 0; c < channels; c++) y[c] = new float[outFrames];

            float[] tail = null; // 上一帧后半段（参考声道），WSOLA 连续性锚点
            int outPos = 0;
            while (outPos + fLen <= outFrames)
            {
                int baseP = (int)((long)outPos * ha / hs);
                int d;
                if (tail == null)
                {
                    d = baseP;
                    if (d + fLen > frames) break;
                }
                else
                {
                    int half = fLen / 2;
                    int lo = Math.Max(0, baseP - search);
                    int hi = Math.Min(frames - half - 1, baseP + search);
                    if (lo > hi) break;
                    int step = Math.Max(1, search / 40);
                    double best = -1e30;
                    d = lo;
                    for (int cand = lo; cand <= hi; cand += step)
                    {
                        double score = 0;
                        for (int i = 0; i < half; i++)
                            score += (double)x[0][cand + i] * tail[i];
                        if (score > best) { best = score; d = cand; }
                    }
                    if (d + fLen > frames) d = frames - fLen;
                    if (d < 0) break;
                }

                for (int c = 0; c < channels; c++)
                {
                    float[] src = x[c];
                    float[] dst = y[c];
                    for (int i = 0; i < fLen; i++)
                        dst[outPos + i] += src[d + i] * win[i];
                }
                tail = new float[fLen / 2];
                for (int i = 0; i < fLen / 2; i++) tail[i] = x[0][d + fLen / 2 + i];
                outPos += hs;
            }

            // Hann@50% 重叠相加的窗和恒为 1，无需归一化；转回交错 PCM16
            byte[] outPcm = new byte[outFrames * channels * 2];
            for (int i = 0; i < outFrames; i++)
            {
                for (int c = 0; c < channels; c++)
                {
                    float v = y[c][i];
                    if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                    short s16 = (short)(v * 32767f);
                    int idx = (i * channels + c) * 2;
                    outPcm[idx] = (byte)(s16 & 0xff);
                    outPcm[idx + 1] = (byte)((s16 >> 8) & 0xff);
                }
            }
            return outPcm;
        }

        static double Clamp(double v, double lo, double hi) { return v < lo ? lo : (v > hi ? hi : v); }
    }
}
