using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using NAudio.Wave;
using Verse;

namespace RimTalkWatcher.Tts
{
    /// <summary>
    /// 朗读管理器：后台线程队列 + edge-tts 合成（磁盘缓存）+ NAudio 播放。
    /// 设计红线：
    ///   - 合成/播放全部在后台线程，绝不阻塞游戏主线程；
    ///   - 背压：积压超过 3 条丢最旧的（朗读跟不上刷屏时宁缺毋滥）；
    ///   - 引擎抽象：当前 edge-tts；云端引擎（CosyVoice/豆包等）走双模式接口后续接入。
    /// </summary>
    public static class TtsManager
    {
        const int MaxQueue = 3;
        const int MaxCacheFiles = 64;
        // v0.6.6：默认音色跟随游戏语言（此前硬编码中文音色，英文叙事者会被中文声音念英文）
        static string DefaultVoice
        {
            get { return OutputLanguage.IsChinese() ? "zh-CN-XiaoyiNeural" : "en-US-AriaNeural"; }
        }

        static readonly object Lock = new object();
        static readonly Queue<string> Queue = new Queue<string>();
        static Thread _worker;
        static volatile bool _stop;
        static WaveOutEvent _currentOutput;   // 仅供 StopAll 打断当前播放
        static string _currentCacheDir;

        /// <summary>投递一条带标记的评论文本进朗读队列（主线程安全）。</summary>
        public static void Enqueue(string taggedText)
        {
            RimTalkWatcherSettings settings = null;
            if (RimTalkWatcherMod.Instance != null)
                settings = RimTalkWatcherMod.Instance.Settings;
            if (settings == null || !settings.enableTts) return;

            // 没有可念内容（纯标签）就跳过
            string clean = TtsTextParser.StripTags(taggedText);
            if (string.IsNullOrEmpty(clean)) return;

            lock (Lock)
            {
                if (_stop) return;
                while (Queue.Count >= MaxQueue)
                    Queue.Dequeue(); // 丢最旧的
                Queue.Enqueue(taggedText);
                Monitor.PulseAll(Lock);
            }
            EnsureWorker();
        }

        /// <summary>打断当前播放并清空队列（设置里关朗读时调用）。</summary>
        public static void StopAll()
        {
            WaveOutEvent current = null;
            lock (Lock)
            {
                Queue.Clear();
                _stop = true;
                Monitor.PulseAll(Lock);
                current = _currentOutput; // 锁内取引用，避免与播放线程竞争
            }
            try { if (current != null) current.Stop(); } catch { /* 忽略 */ }
        }

        static void EnsureWorker()
        {
            lock (Lock)
            {
                if (_worker != null && _worker.IsAlive) return;
                _stop = false;
                _worker = new Thread(WorkerLoop)
                {
                    IsBackground = true,
                    Name = "RimTalkWatcher-TTS"
                };
                _worker.Start();
            }
        }

        static void WorkerLoop()
        {
            while (true)
            {
                string item = null;
                lock (Lock)
                {
                    while (Queue.Count == 0 && !_stop)
                        Monitor.Wait(Lock, 5000);
                    if (Queue.Count > 0) item = Queue.Dequeue();
                    if (_stop && Queue.Count == 0) return;
                }
                if (item == null) continue;

                try { PlayTagged(item); }
                catch (Exception ex)
                {
                    Log.Warning("[RimTalkWatcher] 朗读失败（不影响游戏）: " + ex.Message);
                }
            }
        }

        static void PlayTagged(string tagged)
        {
            float volume = 1f;
            RimTalkWatcherSettings settings = null;
            if (RimTalkWatcherMod.Instance != null)
                settings = RimTalkWatcherMod.Instance.Settings;
            if (settings != null) volume = settings.ttsVolume;

            List<TtsTextParser.Segment> segments = TtsTextParser.Parse(tagged);
            foreach (TtsTextParser.Segment seg in segments)
            {
                if (_stop) return;

                bool cloudUsed;
                string file;
                try { file = SynthesizeToFile(seg, out cloudUsed); }
                catch (Exception ex)
                {
                    Log.Warning("[RimTalkWatcher] 合成失败，跳过本段: " + ex.Message);
                    continue;
                }

                if (_stop) return;
                // 云端：服务端 rate 会漂移克隆声线，语速偏移改走本地 WSOLA 变速（不变调）。
                // edge-tts：偏移已在 SSML 里体现，本地不再变速。
                PlayFile(file, volume, cloudUsed ? CloudTempo(seg, settings) : 1.0);

                if (seg.PauseMsAfter > 0 && !_stop)
                    Thread.Sleep(seg.PauseMsAfter);
            }
        }

        /// <summary>云端播放变速倍率：设置整体偏移 + 情绪段增量，按 0.7~1.35 夹紧。</summary>
        static double CloudTempo(TtsTextParser.Segment seg, RimTalkWatcherSettings settings)
        {
            int baseOffset = settings != null ? settings.ttsRateOffset : 0;
            int delta = 0;
            if (!string.IsNullOrEmpty(seg.Rate) && seg.Rate.EndsWith("%"))
            {
                int.TryParse(seg.Rate.Substring(0, seg.Rate.Length - 1),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out delta);
            }
            double tempo = 1.0 + (baseOffset + delta) / 100.0;
            return tempo < 0.7 ? 0.7 : (tempo > 1.35 ? 1.35 : tempo);
        }

        static string SynthesizeToFile(TtsTextParser.Segment seg, out bool cloudUsed)
        {
            cloudUsed = false;
            if (_currentCacheDir == null)
                _currentCacheDir = Path.Combine(Path.GetTempPath(), "RimTalkWatcher", "TtsCache");
            if (!Directory.Exists(_currentCacheDir))
                Directory.CreateDirectory(_currentCacheDir);

            RimTalkWatcherSettings settings = null;
            if (RimTalkWatcherMod.Instance != null)
                settings = RimTalkWatcherMod.Instance.Settings;

            // ── 云端引擎（CosyVoice 复刻音色）：服务端语速恒 1.0（克隆音色加速会漂声线），
            //    [情绪] 只折算成服务端音量；拟声词在进合成器前剥掉。失败自动回退 edge-tts。
            if (CloudTtsClient.IsConfigured(settings))
            {
                string ckey = CacheKey("cloud", settings.cloudVoiceId, seg.Text);
                string cfile = Path.Combine(_currentCacheDir, ckey + ".mp3");
                if (File.Exists(cfile) && new FileInfo(cfile).Length > 0)
                {
                    cloudUsed = true;
                    return cfile;
                }
                try
                {
                    byte[] cmp3 = CloudTtsClient.Synthesize(
                        TtsTextParser.SanitizeCloud(seg.Text),
                        settings.cloudEndpoint, settings.CloudApiKeyGet(), settings.cloudVoiceId,
                        CloudVolumePercent(seg.Volume));
                    File.WriteAllBytes(cfile, cmp3);
                    TrimCache();
                    cloudUsed = true;
                    return cfile;
                }
                catch (Exception ex)
                {
                    Log.Warning("[RimTalkWatcher] 云端合成失败，回退 edge-tts: " + ex.Message);
                }
            }

            // ── edge-tts 兜底 ──
            string key = CacheKey(DefaultVoice, ComposeRate(seg.Rate), seg.Volume, seg.Text);
            string file = Path.Combine(_currentCacheDir, key + ".mp3");
            if (File.Exists(file) && new FileInfo(file).Length > 0)
                return file;

            byte[] mp3 = EdgeTtsClient.Synthesize(seg.Text,
                DefaultVoice,
                ComposeRate(seg.Rate), seg.Volume, 20000);
            File.WriteAllBytes(file, mp3);

            TrimCache();
            return file;
        }

        /// <summary>
        /// [情绪] → 云端服务端音量（0~100，默认约 50）。语速增量在云端被刻意忽略。
        /// </summary>
        static int CloudVolumePercent(string prosodyVolume)
        {
            int delta = 0;
            if (!string.IsNullOrEmpty(prosodyVolume) && prosodyVolume.EndsWith("%"))
            {
                int.TryParse(prosodyVolume.Substring(0, prosodyVolume.Length - 1),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out delta);
            }
            int v = 50 + delta;
            return v < 5 ? 5 : (v > 100 ? 100 : v);
        }

        static void PlayFile(string path, float volume, double tempo)
        {
            using (WaveOutEvent output = new WaveOutEvent())
            {
                lock (Lock)
                {
                    if (_stop) return;
                    _currentOutput = output;
                }
                if (tempo > 0.98 && tempo < 1.02)
                {
                    using (MediaFoundationReader reader = new MediaFoundationReader(path))
                    {
                        double est = reader.Length > 0
                            ? reader.Length / (double)reader.WaveFormat.AverageBytesPerSecond
                            : 60.0;
                        long len = reader.Length;
                        PlayVia(output, reader, volume, delegate { return reader.Position >= len; }, est);
                    }
                    return;
                }

                // 本地 WSOLA 变速：解码全量 PCM → 时域拉伸（不变音高/声线）→ 内存播放
                byte[] stretched;
                WaveFormat fmt;
                using (MediaFoundationReader reader = new MediaFoundationReader(path))
                {
                    fmt = reader.WaveFormat;
                    using (MemoryStream ms = new MemoryStream())
                    {
                        byte[] buf = new byte[65536];
                        int n;
                        while ((n = reader.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                        stretched = Wsola.Stretch(ms.ToArray(), fmt.Channels, fmt.SampleRate, tempo);
                    }
                }
                if (_stop) return;

                var buffered = new BufferedWaveProvider(fmt);
                buffered.BufferDuration = TimeSpan.FromSeconds(120);
                buffered.AddSamples(stretched, 0, stretched.Length);
                double estSec = stretched.Length / (double)fmt.AverageBytesPerSecond;
                PlayVia(output, buffered, volume, delegate { return buffered.BufferedBytes == 0; }, estSec);
            }
        }

        /// <summary>
        /// 播放并等待结束。退出条件（任一）：
        ///   1. exhausted() 为真（数据耗尽）——WaveOutEvent 播完后 PlaybackState 仍停在 Playing，
        ///      单靠它判断会永久卡死播放线程（v0.6.1 实锤 bug：第一句播完全哑）；
        ///   2. 看门狗超时（预估时长 ×1.5 + 5s）——兜底防一切意外挂起。
        /// </summary>
        static void PlayVia(WaveOutEvent output, IWaveProvider provider, float volume,
                            Func<bool> exhausted, double estimatedSeconds)
        {
            try
            {
                output.Volume = volume;
                output.Init(provider);
                output.Play();
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                double timeout = estimatedSeconds * 1.5 + 5.0;
                while (output.PlaybackState == PlaybackState.Playing && !_stop)
                {
                    bool done = false;
                    try { done = exhausted(); } catch { done = false; }
                    if (done)
                    {
                        Thread.Sleep(300); // 排空末端缓冲，避免尾巴被切
                        break;
                    }
                    if (sw.Elapsed.TotalSeconds > timeout)
                    {
                        Log.Warning("[RimTalkWatcher] 播放看门狗超时，跳到下一段（预估 " + (int)estimatedSeconds + "s）");
                        break;
                    }
                    Thread.Sleep(80);
                }
            }
            finally
            {
                try { output.Stop(); } catch { /* 忽略 */ }
            }
        }

        static void TrimCache()
        {
            try
            {
                DirectoryInfo dir = new DirectoryInfo(_currentCacheDir);
                FileInfo[] files = dir.GetFiles("*.mp3");
                if (files.Length <= MaxCacheFiles) return;
                Array.Sort(files, delegate (FileInfo a, FileInfo b) { return a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc); });
                for (int i = 0; i < files.Length - MaxCacheFiles; i++)
                    File.Delete(files[i].FullName);
            }
            catch { /* 缓存清理失败不影响朗读 */ }
        }

        /// <summary>
        /// 语速合成：情绪段增量（段内相对值）+ 设置里的整体语速偏移（默认 -6%，闲聊感）。
        /// 例：偏移 -6、悲伤增量 -8 → 最终 -14%。
        /// </summary>
        static string ComposeRate(string segDelta)
        {
            int baseOffset = 0;
            RimTalkWatcherSettings settings = null;
            if (RimTalkWatcherMod.Instance != null)
                settings = RimTalkWatcherMod.Instance.Settings;
            if (settings != null) baseOffset = settings.ttsRateOffset;

            int delta = 0;
            if (!string.IsNullOrEmpty(segDelta) && segDelta.EndsWith("%"))
            {
                int.TryParse(segDelta.Substring(0, segDelta.Length - 1),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out delta);
            }
            int final = baseOffset + delta;
            return (final >= 0 ? "+" : "") + final.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
        }

        static string CacheKey(params string[] parts)
        {
            using (SHA1 sha = SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("|", parts)));
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
