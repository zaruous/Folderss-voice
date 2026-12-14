using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using FolderssVoice.Core;
using SherpaOnnx;

namespace FolderssVoice.Worker
{
    /// <summary>
    /// 사용법: FolderssVoice.Worker transcribe --wav 녹음.wav --out 결과.json --seg 분할.onnx --emb 임베딩.onnx
    ///           --asr whisper|zipformer-ko --asr-model a.onnx[;b.onnx[;c.onnx]] --tokens tokens.txt [--lang ko|en|ja|zh|auto] [--speakers N] [--threads N]
    ///         또는 --asr api --api-url http://서버/v1/audio/transcriptions [--api-model 이름]  (API 키는 환경 변수 FOLDERSS_VOICE_API_KEY)
    ///         api: 화자 분리는 이 PC에서 하고, 줄마다 잘라낸 소리(16 kHz WAV)만 OpenAI 호환 서버로 보내 글을 받는다.
    /// 표준 출력: 한 줄에 하나씩 "progress 단계 0~1" (단계: load, diarize, recognize). 끝나면 "done".
    /// 오류: 표준 오류에 한 줄, 종료 코드 1. 결과는 <see cref="Transcript"/> JSON.
    /// 받아쓰기(스트리밍): FolderssVoice.Worker listen … — <see cref="Listener"/>.
    /// 성능 측정: FolderssVoice.Worker bench … — <see cref="Benchmark"/>.
    /// </summary>
    internal static class Program
    {
        /// <summary>
        /// 사람 수를 모를 때 화자를 묶는 문턱값(두 무리 평균 거리 1-코사인, 클수록 적은 사람으로 묶인다). 앱 쪽 DiarizationSettings.DefaultThreshold와 같아야 한다(단위 시험이 확인).
        /// 줄 단위 묶기 + ERes2NetV2에서 시험 대화·드라마 두 편이 0.55~0.65에서 모두 맞아 가운데(2026-12-13).
        /// </summary>
        private const float DefaultThreshold = 0.6f;

        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            if (args.Length > 0 && args[0] == "listen")
            {
                try
                {
                    return Listener.Run(ParseOptions(args.Skip(1).ToArray()));
                }
                catch (Exception ex)
                {
                    Listener.Emit(DictationMessage.MakeError(DictationMessage.CodeOther, "이 PC 받아쓰기 엔진 오류: " + ex.Message.Replace('\n', ' '), true));
                    return 1;
                }
            }
            if (args.Length > 0 && args[0] == "bench")
            {
                try
                {
                    Benchmark.Run(ParseOptions(args.Skip(1).ToArray()));
                    Console.WriteLine("done");
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message.Replace('\n', ' '));
                    return 1;
                }
            }
            try
            {
                if (args.Length == 0 || args[0] != "transcribe")
                    throw new ArgumentException("첫 인수는 transcribe 또는 listen 이어야 합니다.");
                var o = ParseOptions(args.Skip(1).ToArray());
                Transcribe(o);
                Console.WriteLine("done");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message.Replace('\n', ' '));
                return 1;
            }
        }

        internal static Dictionary<string, string> ParseOptions(string[] args)
        {
            var o = new Dictionary<string, string>();
            for (int i = 0; i + 1 < args.Length; i += 2)
            {
                if (!args[i].StartsWith("--"))
                    throw new ArgumentException("알 수 없는 인수: " + args[i]);
                o[args[i].Substring(2)] = args[i + 1];
            }
            return o;
        }

        internal static string Need(Dictionary<string, string> o, string key)
        {
            if (!o.TryGetValue(key, out var v) || string.IsNullOrEmpty(v))
                throw new ArgumentException("--" + key + " 가 필요합니다.");
            return v;
        }

        internal static void Progress(string stage, double value)
        {
            Console.WriteLine("progress " + stage + " " + Math.Max(0, Math.Min(1, value)).ToString("0.000", CultureInfo.InvariantCulture));
        }

        private static void Transcribe(Dictionary<string, string> o)
        {
            const int Rate = 16000;
            string wav = Need(o, "wav"), output = Need(o, "out");
            int threads = o.TryGetValue("threads", out var th) ? int.Parse(th, CultureInfo.InvariantCulture) : Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1));
            int speakers = o.TryGetValue("speakers", out var sp) ? int.Parse(sp, CultureInfo.InvariantCulture) : 0;
            string lang = o.TryGetValue("lang", out var lg) ? lg : "ko";
            float threshold = o.TryGetValue("threshold", out var tv) ? float.Parse(tv, CultureInfo.InvariantCulture) : DefaultThreshold;

            Progress("load", 0);
            var audio = WavAudio.Resample(WavAudio.ReadMono(wav, out int sourceRate), sourceRate, Rate);
            double duration = (double)audio.Length / Rate;
            Progress("load", 1);

            // 1. 화자 분리: 누가 언제 말했나
            var turns = Diarize(audio, Need(o, "seg"), Need(o, "emb"), speakers, threshold, threads);

            // 2. 줄 만들기. 기본은 줄(말 조각) 단위로 목소리를 다시 뽑아 묶는다(SpeakerClustering — 분할 모델이 화자 전환을 못 잡는 영상 대비).
            //    --cluster sherpa 면 예전처럼 sherpa-onnx가 묶은 화자를 그대로 쓴다(비교용)
            List<TranscriptLine> lines;
            if (o.TryGetValue("cluster", out var cm) && cm == "sherpa")
                lines = BuildLines(turns);
            else
            {
                var pieces = SpeakerClustering.MakePieces(turns.Select(t => ((double)t.Start, (double)t.End)));
                var embeddings = Embed(audio, pieces, Need(o, "emb"), threads);
                var labels = SpeakerClustering.Cluster(embeddings, pieces, speakers, threshold);
                lines = SpeakerClustering.BuildLines(pieces, labels, SpeakerClustering.Overlaps(turns.Select(t => ((double)t.Start, (double)t.End, t.Speaker)).ToList()));
            }

            // 3. 줄마다 인식
            string kind = Need(o, "asr");
            if (kind == "zipformer-ko" && !ContentLanguage.IsKoreanArgument(lang))
                throw new ArgumentException("zipformer-ko는 한국어 전용입니다(--lang " + lang + "). Whisper·서버를 쓰세요.");
            if (kind == "none")       // 화자 분리만(시험·문턱값 조정용)
                foreach (var line in lines) line.Text = "-";
            else
            {
                using (var recognizer = kind == "api"
                    ? (IRecognizer)new ApiRecognizer(Need(o, "api-url"), o.TryGetValue("api-model", out var am) ? am : "whisper-1", ContentLanguage.ForServer(lang), Environment.GetEnvironmentVariable("FOLDERSS_VOICE_API_KEY"))
                    : kind == "zipformer-ko"
                        ? new StreamingRecognizer(Need(o, "asr-model"), Need(o, "tokens"), threads)
                        : new LocalRecognizer(CreateRecognizer(kind, Need(o, "asr-model"), Need(o, "tokens"), lang, threads), kind == "whisper"))
                {
                    for (int i = 0; i < lines.Count; i++)
                    {
                        Progress("recognize", (double)i / lines.Count);
                        var line = lines[i];
                        int from = Math.Max(0, (int)((line.Start - 0.1) * Rate)), to = Math.Min(audio.Length, (int)((line.End + 0.1) * Rate));
                        if (to - from < Rate * 0.25)
                            continue;       // 너무 짧은 소리는 인식기가 없는 말을 지어내기 쉽다
                        var piece = new float[to - from];
                        Array.Copy(audio, from, piece, 0, piece.Length);
                        line.Text = CleanText(recognizer.Recognize(piece, Rate));
                    }
                }
            }
            Progress("recognize", 1);

            var transcript = new Transcript { Engine = (kind == "api" ? "api:" + new Uri(o["api-url"]).Host : kind) + " + pyannote-segmentation-3.0" };
            foreach (int id in lines.Select(l => int.Parse(l.Speaker, CultureInfo.InvariantCulture)).Distinct().OrderBy(x => x))
                transcript.Speakers.Add(new TranscriptSpeaker { Id = "S" + (id + 1), Name = "화자 " + (id + 1) });
            foreach (var line in lines.Where(l => !string.IsNullOrWhiteSpace(l.Text)))
            {
                line.Speaker = "S" + (int.Parse(line.Speaker, CultureInfo.InvariantCulture) + 1);
                line.Start = Math.Round(line.Start, 2);
                line.End = Math.Round(Math.Min(line.End, duration), 2);
                transcript.Lines.Add(line);
            }
            transcript.RemoveUnusedSpeakers();
            transcript.Save(output);
        }

        private static List<OfflineSpeakerDiarizationSegment> Diarize(float[] audio, string segModel, string embModel, int speakers, float threshold, int threads)
        {
            using (var sd = new OfflineSpeakerDiarization(DiarizationConfig(segModel, embModel, speakers, threshold, threads)))
                return Diarize(sd, audio);
        }

        internal static OfflineSpeakerDiarizationConfig DiarizationConfig(string segModel, string embModel, int speakers, float threshold, int threads)
        {
            var config = new OfflineSpeakerDiarizationConfig();
            config.Segmentation.Pyannote.Model = segModel;
            config.Segmentation.NumThreads = threads;
            config.Embedding.Model = embModel;
            config.Embedding.NumThreads = threads;
            config.Clustering.NumClusters = speakers > 0 ? speakers : -1;   // 사람 수를 알면 그대로, 모르면 문턱값으로 정한다
            config.Clustering.Threshold = threshold;
            config.MinDurationOn = 0.3f;
            config.MinDurationOff = 0.5f;
            return config;
        }

        internal static List<OfflineSpeakerDiarizationSegment> Diarize(OfflineSpeakerDiarization sd, float[] audio)
        {
            if (sd.SampleRate != 16000)
                throw new InvalidDataException("화자 분리 모델의 샘플레이트가 16 kHz가 아닙니다: " + sd.SampleRate);
            OfflineSpeakerDiarizationProgressCallback callback = (done, total, arg) =>
            {
                Progress("diarize", total > 0 ? (double)done / total : 0);
                return 0;
            };
            var result = sd.ProcessWithCallback(audio, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            Progress("diarize", 1);
            return result.OrderBy(s => s.Start).ToList();
        }

        /// <summary>말 조각마다 목소리 벡터(길이 1). <see cref="SpeakerClustering.MinEmbed"/>보다 짧으면 null.</summary>
        private static List<float[]> Embed(float[] audio, List<(double Start, double End)> pieces, string embModel, int threads)
        {
            using (var extractor = new SpeakerEmbeddingExtractor(new SpeakerEmbeddingExtractorConfig { Model = embModel, NumThreads = threads }))
                return Embed(extractor, audio, pieces);
        }

        internal static List<float[]> Embed(SpeakerEmbeddingExtractor extractor, float[] audio, List<(double Start, double End)> pieces)
        {
            const int Rate = 16000;
            var result = new List<float[]>();
            foreach (var p in pieces)
            {
                int from = Math.Max(0, (int)(p.Start * Rate)), to = Math.Min(audio.Length, (int)(p.End * Rate));
                if (to - from < SpeakerClustering.MinEmbed * Rate)
                {
                    result.Add(null);
                    continue;
                }
                var piece = new float[to - from];
                Array.Copy(audio, from, piece, 0, piece.Length);
                using (var stream = extractor.CreateStream())
                {
                    stream.AcceptWaveform(Rate, piece);
                    stream.InputFinished();
                    var e = extractor.Compute(stream);
                    double norm = Math.Sqrt(e.Sum(v => (double)v * v));
                    result.Add(norm > 0 ? e.Select(v => (float)(v / norm)).ToArray() : null);
                }
            }
            return result;
        }

        /// <summary>시각 순 화자 구간 → 줄. 같은 화자가 0.6초 안에 다시 말하면 한 줄로(최대 20초), 다른 화자와 0.2초 넘게 겹치면 겹침 표시.</summary>
        internal static List<TranscriptLine> BuildLines(List<OfflineSpeakerDiarizationSegment> turns)
        {
            var lines = new List<TranscriptLine>();
            foreach (var t in turns)
            {
                string speaker = t.Speaker.ToString(CultureInfo.InvariantCulture);
                var last = lines.Count > 0 ? lines[lines.Count - 1] : null;
                if (last != null && last.Speaker == speaker && t.Start - last.End < 0.6 && t.End - last.Start <= 20)
                    last.End = Math.Max(last.End, t.End);
                else
                    lines.Add(new TranscriptLine { Start = t.Start, End = t.End, Speaker = speaker, Text = "" });
            }
            foreach (var a in lines)
                a.Overlap = lines.Any(b => b.Speaker != a.Speaker && Math.Min(a.End, b.End) - Math.Max(a.Start, b.Start) > 0.2);
            return lines;
        }

        internal static OfflineRecognizer CreateRecognizer(string kind, string models, string tokens, string lang, int threads)
        {
            var config = new OfflineRecognizerConfig();
            config.ModelConfig.Tokens = tokens;
            config.ModelConfig.NumThreads = threads;
            var files = models.Split(';');
            if (kind == "whisper")
            {
                if (files.Length != 2)
                    throw new ArgumentException("whisper는 --asr-model 인코더;디코더 두 파일이 필요합니다.");
                config.ModelConfig.Whisper.Encoder = files[0];
                config.ModelConfig.Whisper.Decoder = files[1];
                config.ModelConfig.Whisper.Language = ContentLanguage.ForWhisper(lang);     // auto → 빈 값(sherpa-onnx가 소리에서 감지)
                config.ModelConfig.Whisper.Task = "transcribe";
            }
            else
                throw new ArgumentException("알 수 없는 인식 엔진: " + kind);
            return new OfflineRecognizer(config);
        }

        internal interface IRecognizer : IDisposable
        {
            string Recognize(float[] samples, int sampleRate);
        }

        internal sealed class LocalRecognizer : IRecognizer
        {
            private readonly OfflineRecognizer _recognizer;
            private readonly bool _whisper;
            public LocalRecognizer(OfflineRecognizer recognizer, bool whisper) { _recognizer = recognizer; _whisper = whisper; }

            public string Recognize(float[] samples, int sampleRate)
            {
                using (var stream = _recognizer.CreateStream())
                {
                    if (_whisper)   // 기본 한도(초당 6토큰)는 한국어에서 문장 끝이 잘린다
                        stream.SetOption("max_tokens_per_second", "20");
                    stream.AcceptWaveform(sampleRate, samples);
                    _recognizer.Decode(stream);
                    return stream.Result.Text;
                }
            }

            public void Dispose() { _recognizer.Dispose(); }
        }

        /// <summary>
        /// 스트리밍 모델(한국어 Zipformer)로 잘라낸 구간 하나를 인식: 스트림 하나에 끝까지 넣고 입력을 닫은 뒤 결과를 읽는다.
        /// 끝점 규칙은 끈다(구간 중간 쉼에서 글이 비워지지 않게). 앞에 1초 무음(없으면 첫 낱말들이 빠짐), 끝에 0.6초 무음(마지막 말이 잘리지 않게)을 넣는다.
        /// </summary>
        private sealed class StreamingRecognizer : IRecognizer
        {
            private readonly OnlineRecognizer _recognizer;

            public StreamingRecognizer(string models, string tokens, int threads)
            {
                var files = models.Split(';');
                if (files.Length != 3)
                    throw new ArgumentException("zipformer-ko는 --asr-model 인코더;디코더;조이너 세 파일이 필요합니다.");
                var config = new OnlineRecognizerConfig();
                config.FeatConfig.SampleRate = 16000;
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
                _recognizer = new OnlineRecognizer(config);
            }

            public string Recognize(float[] samples, int sampleRate)
            {
                using (var stream = _recognizer.CreateStream())
                {
                    stream.AcceptWaveform(sampleRate, new float[sampleRate * Listener.LeadSilenceMs / 1000]);    // 앞 무음이 없으면 첫 낱말들을 빠뜨린다
                    stream.AcceptWaveform(sampleRate, samples);
                    stream.AcceptWaveform(sampleRate, new float[sampleRate * 6 / 10]);
                    stream.InputFinished();
                    while (_recognizer.IsReady(stream))
                        _recognizer.Decode(stream);
                    return _recognizer.GetResult(stream).Text;
                }
            }

            public void Dispose() { _recognizer.Dispose(); }
        }

        private static string CleanText(string text)
        {
            return (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        }
    }
}
