using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using FolderssVoice.Core;
using SherpaOnnx;

namespace FolderssVoice.Worker
{
    /// <summary>
    /// 성능 측정(설정 > 녹음기 > [설치] 탭의 [성능 측정]): 코드로 만든 결정적 의사 음성(<see cref="BenchSignal"/>)으로 모델을 실제 쓰는 방식대로 돌려
    /// 모델 올리는 시간·처리 시간 / 소리 길이(RTF)·최대 메모리를 잰다. 인식 결과(내용 정확도)는 보지 않는다.
    /// 사용법: FolderssVoice.Worker bench --model zipformer-ko|whisper --asr-model a.onnx[;b.onnx[;c.onnx]] --tokens t.txt
    ///         또는 --model speakers --seg 분할.onnx --emb 임베딩.onnx
    ///         [--use realtime|refine|transcribe — 기본 스레드를 정하는 용도] [--seconds 10] [--threads N] [--lang ko] [--verbose 1 — 인식 글을 표준 오류로(진단용)]
    /// 스레드 기본값은 실제 쓰는 곳과 같다: realtime = 실시간 자막(Listener, 최대 2, zipformer-ko 기본), refine = 실시간 보정(Refiner, 최대 4, whisper 기본),
    /// transcribe = 자막 만들기(최대 8, speakers 기본 — Whisper large-v3는 --use transcribe).
    /// 표준 출력: "progress load 0~1", "progress bench 0~1" 줄, 끝에 JSON 한 줄
    /// {"model":…,"rtf":…,"loadMs":…,"processMs":…,"peakMB":…,"audioSeconds":…,"threads":…}, 그리고 "done". 오류는 표준 오류 한 줄 + 종료 코드 1.
    /// </summary>
    internal static class Benchmark
    {
        private const int Rate = BenchSignal.Rate;

        public static void Run(Dictionary<string, string> o)
        {
            string model = Program.Need(o, "model");
            double seconds = o.TryGetValue("seconds", out var sv) ? double.Parse(sv, CultureInfo.InvariantCulture) : 10;
            if (seconds < 1 || seconds > 120)
                throw new ArgumentException("--seconds는 1~120 사이여야 합니다.");
            int cores = Environment.ProcessorCount;
            string use = o.TryGetValue("use", out var us) ? us : model == "zipformer-ko" ? "realtime" : model == "speakers" ? "transcribe" : "refine";
            int threads = o.TryGetValue("threads", out var th) ? int.Parse(th, CultureInfo.InvariantCulture)
                : use == "realtime" ? Math.Max(1, Math.Min(2, cores - 1))
                : use == "transcribe" ? Math.Max(1, Math.Min(8, cores - 1))
                : use == "refine" ? Math.Max(1, Math.Min(4, cores - 2))
                : throw new ArgumentException("알 수 없는 --use: " + use);
            string lang = o.TryGetValue("lang", out var lg) ? lg : "ko";
            var audio = BenchSignal.Make(seconds);

            long loadMs, processMs;
            Program.Progress("load", 0);
            switch (model)
            {
                case "zipformer-ko": Streaming(o, audio, threads, out loadMs, out processMs); break;
                case "whisper": Offline(model, o, audio, lang, threads, out loadMs, out processMs); break;
                case "speakers": Speakers(o, audio, threads, out loadMs, out processMs); break;
                default: throw new ArgumentException("알 수 없는 --model: " + model);
            }
            Program.Progress("bench", 1);

            var self = Process.GetCurrentProcess();
            self.Refresh();
            var result = new
            {
                model,
                rtf = Math.Round(processMs / 1000.0 / seconds, 4),
                loadMs,
                processMs,
                peakMB = self.PeakWorkingSet64 / (1024 * 1024),
                audioSeconds = seconds,
                threads
            };
            Console.WriteLine(JsonSerializer.Serialize(result));
        }

        private static void Need(params string[] files)
        {
            foreach (var f in files)
                if (!File.Exists(f))
                    throw new FileNotFoundException("모델 파일이 없습니다: " + f);
        }

        /// <summary>실시간 자막 1단계와 같게: 앞 무음을 넣고(시간에 넣지 않음) 0.1초씩 넣으며 그때마다 디코딩.</summary>
        private static void Streaming(Dictionary<string, string> o, float[] audio, int threads, out long loadMs, out long processMs)
        {
            var files = Program.Need(o, "asr-model").Split(';');
            if (files.Length != 3)
                throw new ArgumentException("zipformer-ko는 --asr-model 인코더;디코더;조이너 세 파일이 필요합니다.");
            string tokens = Program.Need(o, "tokens");
            Need(files[0], files[1], files[2], tokens);
            var config = new OnlineRecognizerConfig();
            config.FeatConfig.SampleRate = Rate;
            config.FeatConfig.FeatureDim = 80;
            config.ModelConfig.Transducer.Encoder = files[0];
            config.ModelConfig.Transducer.Decoder = files[1];
            config.ModelConfig.Transducer.Joiner = files[2];
            config.ModelConfig.Tokens = tokens;
            config.ModelConfig.NumThreads = threads;
            config.ModelConfig.Provider = "cpu";
            config.DecodingMethod = "greedy_search";
            config.MaxActivePaths = 4;
            config.EnableEndpoint = 0;
            var watch = Stopwatch.StartNew();
            using (var recognizer = new OnlineRecognizer(config))
            using (var stream = recognizer.CreateStream())
            {
                loadMs = watch.ElapsedMilliseconds;
                Program.Progress("load", 1);
                stream.AcceptWaveform(Rate, new float[Rate * Listener.LeadSilenceMs / 1000]);
                while (recognizer.IsReady(stream))
                    recognizer.Decode(stream);
                watch.Restart();
                int chunk = Rate / 10;
                for (int at = 0; at < audio.Length; at += chunk)
                {
                    var piece = new float[Math.Min(chunk, audio.Length - at)];
                    Array.Copy(audio, at, piece, 0, piece.Length);
                    stream.AcceptWaveform(Rate, piece);
                    while (recognizer.IsReady(stream))
                        recognizer.Decode(stream);
                    if (at % Rate == 0)
                        Program.Progress("bench", (double)at / audio.Length);
                }
                stream.InputFinished();
                while (recognizer.IsReady(stream))
                    recognizer.Decode(stream);
                recognizer.GetResult(stream);
                processMs = watch.ElapsedMilliseconds;
            }
        }

        /// <summary>보정·자막 만들기와 같게: 말 덩어리 하나씩(5초 조각) 따로 인식. Whisper는 조각 길이와 상관없이 30초 창을 처리하므로 짧은 조각이 더 비싸다(보수적).</summary>
        private static void Offline(string kind, Dictionary<string, string> o, float[] audio, string lang, int threads, out long loadMs, out long processMs)
        {
            string models = Program.Need(o, "asr-model"), tokens = Program.Need(o, "tokens");
            Need(models.Split(';').Concat(new[] { tokens }).ToArray());
            var watch = Stopwatch.StartNew();
            using (var recognizer = new Program.LocalRecognizer(Program.CreateRecognizer(kind, models, tokens, lang, threads), kind == "whisper"))
            {
                loadMs = watch.ElapsedMilliseconds;
                Program.Progress("load", 1);
                watch.Restart();
                int chunk = Rate * 5;
                for (int at = 0; at < audio.Length; at += chunk)
                {
                    Program.Progress("bench", (double)at / audio.Length);
                    var piece = new float[Math.Min(chunk, audio.Length - at)];
                    Array.Copy(audio, at, piece, 0, piece.Length);
                    string text = recognizer.Recognize(piece, Rate);
                    if (o.TryGetValue("verbose", out var vb) && vb == "1")
                        Console.Error.WriteLine("text " + (text ?? "").Replace('\n', ' '));
                }
                processMs = watch.ElapsedMilliseconds;
            }
        }

        /// <summary>자막 만들기의 화자 나누기와 같게: sherpa-onnx 화자 분리(분할 + 목소리) 뒤 1.5초 조각마다 목소리 벡터(줄 단위 묶기).</summary>
        private static void Speakers(Dictionary<string, string> o, float[] audio, int threads, out long loadMs, out long processMs)
        {
            string seg = Program.Need(o, "seg"), emb = Program.Need(o, "emb");
            Need(seg, emb);
            var watch = Stopwatch.StartNew();
            using (var sd = new OfflineSpeakerDiarization(Program.DiarizationConfig(seg, emb, 0, DiarizationSettings.DefaultThreshold, threads)))
            using (var extractor = new SpeakerEmbeddingExtractor(new SpeakerEmbeddingExtractorConfig { Model = emb, NumThreads = threads }))
            {
                loadMs = watch.ElapsedMilliseconds;
                Program.Progress("load", 1);
                watch.Restart();
                Program.Diarize(sd, audio);
                Program.Progress("bench", 0.5);
                var pieces = new List<(double Start, double End)>();
                double length = (double)audio.Length / Rate;
                for (double t = 0; t + 0.5 < length; t += 1.5)
                    pieces.Add((t, Math.Min(length, t + 1.5)));
                Program.Embed(extractor, audio, pieces);
                processMs = watch.ElapsedMilliseconds;
            }
        }
    }
}
