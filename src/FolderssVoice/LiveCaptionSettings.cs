using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Folderss.Plugins;
using FolderssVoice.Core;
using FolderssVoice.Platform;

namespace FolderssVoice
{
    /// <summary>
    /// 실시간 자막 설정(엔진·보정)과 그 상태 판단, 연결 테스트. 설정 > 녹음기 탭이 고르고, 음성 관리자 화면(<see cref="LiveCaptionPanel"/>)은
    /// 스위치만 보이며 여기서 읽은 값으로 시작한다.
    /// </summary>
    internal static class LiveCaptionSettings
    {
        public const string EngineLocal = "local", EngineServer = "server", EngineWindows = "windows";
        public const string RefineNone = "none";

        public static string ModelFolder(IPluginManager m) { return Path.Combine(m.DataDirectory, "models"); }

        /// <summary>엔진이 '서버'일 때 쓸 서버(설정 > 녹음기 > 외부 서버 목록에서 고른 것). 없으면 빈 서버(Usable false).</summary>
        public static ApiSettings Server(IPluginManager m) { return ApiServers.Find(m, Get(m, LiveCaptionPanel.KeyServer)); }

        public static string Engine(IPluginManager m)
        {
            string e = Get(m, LiveCaptionPanel.KeyEngine);
            return e == EngineServer || e == EngineWindows ? e : EngineLocal;
        }

        /// <summary>고른 보정 키(기본 Whisper small).</summary>
        public static string RefineKey(IPluginManager m)
        {
            string r = Get(m, LiveCaptionPanel.KeyRefine);
            return r == RefineNone || RefineModels.Any(x => x.Key == r) ? r : ModelCatalog.WhisperSmall.Key;
        }

        public static readonly AsrModel[] RefineModels = { ModelCatalog.WhisperSmall, ModelCatalog.SenseVoice };

        public static string RefineLabel(string key)
        {
            return key == ModelCatalog.WhisperSmall.Key ? "Whisper small (OpenAI)"
                : key == ModelCatalog.SenseVoice.Key ? "SenseVoice (Alibaba, 라이선스 확인 필요)"
                : "보정 없음";
        }

        public static AsrModel RefineModelOf(string key) { return RefineModels.FirstOrDefault(x => x.Key == key); }

        /// <summary>시작할 때 쓸 보정 모델: 골랐고 이 PC에 있으면 그것, 아니면 null(1단계 글만).</summary>
        public static AsrModel RefineToUse(IPluginManager m)
        {
            var model = RefineModelOf(RefineKey(m));
            return model != null && ModelCatalog.Missing(ModelFolder(m), model.Files).Count == 0 ? model : null;
        }

        /// <summary>이 PC 엔진(sherpa-onnx 실행기)이 1단계로 돌리는 받아쓰기 모델 이름 — 엔진 이름과 구분해 보인다.</summary>
        public const string LocalModelLabel = "한국어 스트리밍 Zipformer (k2-fsa, KsponSpeech 학습, 142MB)";

        public static string EngineLabel(IPluginManager m, string engine)
        {
            switch (engine)
            {
                case EngineServer:
                    var api = Server(m);
                    return "서버: " + (api.Usable ? api.DisplayName : "외부 인식 서버");
                case EngineWindows: return "Windows 음성 인식";
                default: return "이 PC (sherpa-onnx)";
            }
        }

        /// <summary>콘텐츠 언어(설정 > 녹음기 > [언어], 기본 한국어).</summary>
        public static string Language(IPluginManager m) { return ContentLanguage.Get(k => Get(m, k)); }

        /// <summary>이 PC 엔진(1단계 한국어 스트리밍 Zipformer)이 그 언어를 받아쓸 수 없는 이유(null이면 됨).</summary>
        public static string LocalLanguageReason(string language)
        {
            return ContentLanguage.IsKorean(language) ? null
                : "이 PC 엔진(한국어 스트리밍 Zipformer)은 한국어 전용입니다(콘텐츠 언어: " + ContentLanguage.Label(language) + ") — 설정 > 녹음기 > 언어를 한국어로 두거나 엔진을 서버로 바꾸세요.";
        }

        /// <summary>
        /// 그 엔진을 지금 켤 수 없는 이유(null이면 켤 수 있음). <paramref name="keepSwitch"/>: 이유가 모델 없음·언어처럼 받거나 설정만 바꾸면 되는 것
        /// (허용 문제가 아님) — 저장된 스위치를 끄지 않아 고치면 다시 켜진다.
        /// </summary>
        public static string Reason(IPluginManager m, string engine, out bool keepSwitch)
        {
            keepSwitch = false;
            switch (engine)
            {
                case EngineServer:
                    var api = Server(m);
                    return api.Usable ? null
                        : string.IsNullOrWhiteSpace(api.Url) ? "설정 > 녹음기 > 외부 서버에서 서버를 추가하고 전송을 허용해야 켤 수 있습니다."
                        : api.Endpoint == null ? "설정 > 녹음기 > 외부 서버의 주소가 올바르지 않습니다(" + api.DisplayName + ")."
                        : "설정 > 녹음기 > 외부 서버에서 " + api.DisplayName + "로의 전송 허용이 꺼져 있습니다.";
                case EngineWindows:
                    return Get(m, LiveCaptionPanel.KeyWindowsAllowed) == "true" ? null
                        : "설정 > 녹음기에서 'Windows 온라인 음성 인식으로 실시간 자막'을 허용해야 켤 수 있습니다(음성이 Microsoft로 갑니다).";
                default:
                    string language = LocalLanguageReason(Language(m));
                    if (language != null)
                    {
                        keepSwitch = true;
                        return language;
                    }
                    var missing = LocalLiveEngine.MissingModels(ModelFolder(m));
                    keepSwitch = missing.Count > 0;
                    return missing.Count == 0 ? null
                        : "이 PC 받아쓰기 모델(한국어 스트리밍 Zipformer, " + Math.Max(1, missing.Sum(f => f.Size) / 1048576) + "MB)이 없습니다 — 설정 > 녹음기 > 실시간 자막에서 모델 옆 [받기]를 누르세요.";
            }
        }

        /// <summary>받아야 할 파일: 이 PC 엔진이면 스트리밍 모델, 보정을 골랐으면 그 모델.</summary>
        public static List<ModelFile> MissingFor(string modelFolder, string engine, string refineKey)
        {
            var files = new List<ModelFile>();
            if (engine == EngineLocal)
            {
                files.AddRange(LocalLiveEngine.MissingModels(modelFolder));
                var refine = RefineModelOf(refineKey);
                if (refine != null)
                    files.AddRange(ModelCatalog.Missing(modelFolder, refine.Files));
            }
            return files;
        }

        private static string Get(IPluginManager m, string key)
        {
            try { return m.GetSetting(key); }
            catch (Exception) { return null; }
        }

        // ───────────────────────── 연결 테스트 ─────────────────────────

        /// <summary>
        /// 고른 엔진이 실제로 동작하는지 확인한다(설정 창의 [테스트]). 마이크는 쓰지 않는다.
        /// - 이 PC: 작업 프로세스를 띄워 모델(·보정 모델)을 올리고, 무음 1초를 넣어 정상 종료하는지.
        /// - 서버: 무음 1초 WAV를 받아쓰기 요청으로 보내 응답이 오는지(전송 허용이 켜져 있어야 함).
        /// - Windows: 이 PC에 설치된 받아쓰기 언어를 읽을 수 있는지(소리는 보내지 않음).
        /// </summary>
        /// <param name="language">콘텐츠 언어 코드(설정 창에서 저장 전 고른 값일 수 있음).</param>
        public static Task<string> TestAsync(IPluginManager m, string engine, string refineKey, ApiSettings api, string language, CancellationToken cancel)
        {
            switch (engine)
            {
                case EngineServer: return TestServerAsync(api, language, cancel);
                case EngineWindows: return TestWindowsAsync(m, cancel);
                default:
                    string reason = LocalLanguageReason(language);
                    return reason != null ? Task.FromResult("실패: " + reason) : Task.Run(() => TestLocal(m, refineKey, cancel), cancel);
            }
        }

        private static string TestLocal(IPluginManager m, string refineKey, CancellationToken cancel)
        {
            string folder = ModelFolder(m);
            var missing = LocalLiveEngine.MissingModels(folder);
            if (missing.Count > 0)
                return "실패: 받아쓰기 모델(한국어 스트리밍 Zipformer)이 없습니다. 모델 옆 [받기]를 누르세요.";
            var refine = RefineModelOf(refineKey);
            bool refineMissing = refine != null && ModelCatalog.Missing(folder, refine.Files).Count > 0;
            string exe = TranscribeJob.WorkerPath(m.PluginDirectory);
            if (!File.Exists(exe))
                return "실패: 작업 프로세스가 플러그인에 없습니다(" + exe + ").";
            var s = ModelCatalog.KoreanStreaming;
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            foreach (var a in new[] { "listen", "--rate", "16000", "--encoder", Path.Combine(folder, s[0].Name), "--decoder", Path.Combine(folder, s[1].Name),
                "--joiner", Path.Combine(folder, s[2].Name), "--tokens", Path.Combine(folder, s[3].Name), "--trace", "1" })
                info.ArgumentList.Add(a);
            if (refine != null && !refineMissing)
            {
                info.ArgumentList.Add("--second");
                info.ArgumentList.Add(refine.Kind);
                info.ArgumentList.Add("--second-model");
                info.ArgumentList.Add(string.Join(";", refine.Models.Select(f => Path.Combine(folder, f.Name))));
                info.ArgumentList.Add("--second-tokens");
                info.ArgumentList.Add(Path.Combine(folder, refine.Tokens.Name));
                info.ArgumentList.Add("--lang");
                info.ArgumentList.Add(ContentLanguage.Korean);
                info.ArgumentList.Add("--second-wait");
                info.ArgumentList.Add("60000");
            }
            var watch = Stopwatch.StartNew();
            var ready = new ManualResetEventSlim();
            double readyAt = -1;
            string refineLoaded = null, error = null;
            var stderr = new StringBuilder();
            using (var p = new Process { StartInfo = info })
            {
                p.OutputDataReceived += (o, e) =>
                {
                    var msg = DictationMessage.Parse(e.Data);
                    if (msg == null)
                        return;
                    if (msg.Type == DictationMessage.Ready)
                    {
                        readyAt = watch.Elapsed.TotalSeconds;
                        ready.Set();
                    }
                    else if (msg.Type == DictationMessage.Error)
                    {
                        error = msg.Text;
                        ready.Set();
                    }
                };
                p.ErrorDataReceived += (o, e) =>
                {
                    if (e.Data == null)
                        return;
                    int i = e.Data.IndexOf("refine loaded", StringComparison.Ordinal);
                    if (i >= 0)
                    {
                        int t = e.Data.IndexOf("took=", i, StringComparison.Ordinal);
                        refineLoaded = t >= 0 ? e.Data.Substring(t + 5).Replace("ms", "").Trim() : "?";
                    }
                    else if (!e.Data.StartsWith("TRACE ", StringComparison.Ordinal))
                        lock (stderr) stderr.AppendLine(e.Data);
                };
                p.Start();
                JobObject.KillWithParent(p);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                try
                {
                    if (!ready.Wait(TimeSpan.FromSeconds(60), cancel))
                    {
                        p.Kill(true);
                        return "실패: 60초 안에 모델을 올리지 못했습니다.";
                    }
                    if (error != null && readyAt < 0)
                        return "실패: " + error;
                    var silence = new byte[16000 * 4];      // 무음 1초(float32)
                    p.StandardInput.BaseStream.Write(silence, 0, silence.Length);
                    p.StandardInput.Close();
                    if (!p.WaitForExit(70000))
                    {
                        p.Kill(true);
                        return "실패: 작업 프로세스가 끝나지 않습니다.";
                    }
                    p.WaitForExit();
                }
                catch (OperationCanceledException)
                {
                    try { p.Kill(true); } catch (Exception) { }
                    return "취소했습니다.";
                }
                if (p.ExitCode != 0)
                {
                    string last;
                    lock (stderr) last = stderr.ToString().Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0 && !l.Contains("resampler") && !l.Contains("sample_rate")) ?? "";
                    return "실패: 작업 프로세스가 오류로 끝났습니다(종료 코드 " + p.ExitCode + "). " + last;
                }
            }
            var sb = new StringBuilder("정상: 이 PC(sherpa-onnx)가 받아쓰기 모델(한국어 스트리밍 Zipformer)을 " + readyAt.ToString("0.0", CultureInfo.InvariantCulture) + "초에 올렸습니다.");
            if (refine == null)
                sb.Append(" 보정 없음.");
            else if (refineMissing)
                sb.Append(" 보정(" + RefineLabel(refineKey) + ") 모델이 없어 보정 없이 동작합니다 — 보정 모델 옆 [받기]로 받을 수 있습니다.");
            else if (refineLoaded != null)
                sb.Append(" 보정(" + RefineLabel(refineKey) + ")도 " + (double.TryParse(refineLoaded, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ? (ms / 1000).ToString("0.0", CultureInfo.InvariantCulture) + "초에 " : "") + "올렸습니다.");
            else
                sb.Append(" 그러나 보정(" + RefineLabel(refineKey) + ") 모델을 올리지 못했습니다" + (error != null ? ": " + error : "") + " — 보정 없이 동작합니다.");
            return sb.ToString();
        }

        private static async Task<string> TestServerAsync(ApiSettings api, string language, CancellationToken cancel)
        {
            if (string.IsNullOrWhiteSpace(api.Url))
                return "실패: 외부 인식 서버 주소가 없습니다.";
            if (api.Endpoint == null)
                return "실패: 서버 주소가 올바르지 않습니다.";
            if (!api.Allowed)
                return "전송 허용을 켜면 테스트할 수 있습니다(무음 1초를 보냅니다 — 마이크 소리는 보내지 않음).";
            var watch = Stopwatch.StartNew();
            try
            {
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) })
                {
                    string text = await new OpenAiTranscriber(http, api.Endpoint, api.Model, ContentLanguage.ForServer(language), api.ApiKey).RecognizeAsync(new float[16000], 16000, cancel).ConfigureAwait(false);
                    return "정상: " + ApiEndpoint.HostOf(api.Endpoint) + "가 " + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "초에 응답했습니다"
                        + (string.IsNullOrWhiteSpace(text) ? "." : " (무음에 대한 글: \"" + text.Trim() + "\" — 짧은 소리에서 말을 지어내는 서버일 수 있습니다).");
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return "취소했습니다.";
            }
            catch (Exception ex)
            {
                return "실패: " + ex.Message;
            }
        }

        private static async Task<string> TestWindowsAsync(IPluginManager m, CancellationToken cancel)
        {
            try
            {
                var result = await WindowsDictationEngine.LanguagesAsync(m.PluginDirectory, cancel).ConfigureAwait(false);
                if (result == null)
                    return "실패: Windows 음성 인식 작업 프로세스가 응답하지 않습니다.";
                if (result.Type == DictationMessage.Error)
                    return "실패: " + result.Text;
                var items = result.Items ?? new List<DictationLanguage>();
                if (items.Count == 0)
                    return "실패: 이 PC에 받아쓰기용 음성 인식 언어가 없습니다(Windows 설정 > 시간 및 언어 > 음성).";
                bool korean = items.Any(l => string.Equals(l.Tag, "ko-KR", StringComparison.OrdinalIgnoreCase));
                return "정상: 설치된 언어 " + string.Join(", ", items.Select(l => l.ToString()))
                    + (korean ? "." : " — 한국어가 없어 한국어 받아쓰기는 '이 PC' 엔진을 쓰세요.")
                    + " 실제 인식에는 Windows 설정 > 개인 정보 > 음성의 '온라인 음성 인식'도 켜져 있어야 합니다.";
            }
            catch (OperationCanceledException)
            {
                return "취소했습니다.";
            }
            catch (Exception ex)
            {
                return "실패: " + ex.Message;
            }
        }
    }
}
