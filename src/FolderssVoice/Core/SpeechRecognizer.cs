using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderssVoice.Core
{
    /// <summary>
    /// 소리 조각 → 글. 실시간 자막은 이 인터페이스만 쓴다 — 지금은 외부 서버(<see cref="OpenAiTranscriber"/>)뿐이고,
    /// 나중에 이 PC의 모델(sherpa-onnx)로 실시간 인식을 하려면 같은 인터페이스로 끼운다.
    /// </summary>
    public interface ISpeechRecognizer
    {
        /// <summary>
        /// 모노 샘플을 받아쓴다. 실패하면 <see cref="TranscriptionException"/>(취소면 OperationCanceledException).
        /// <paramref name="prompt"/>: 바로 앞에서 인식한 글(문맥). 인식기가 낱말·맞춤법을 이어 맞추는 데 쓴다. 없으면 null.
        /// </summary>
        Task<string> RecognizeAsync(float[] samples, int sampleRate, CancellationToken cancel, string prompt = null);
        /// <summary>화면에 보일 대상(예: 호스트:포트).</summary>
        string Target { get; }
    }

    public sealed class TranscriptionException : Exception
    {
        public TranscriptionException(string message, HttpStatusCode? status = null, Exception inner = null) : base(message, inner) { Status = status; }
        /// <summary>서버가 돌려준 HTTP 상태(연결 실패면 null).</summary>
        public HttpStatusCode? Status { get; }
    }

    /// <summary>
    /// OpenAI 호환 음성 인식(POST …/audio/transcriptions, multipart). 보내는 필드: file(16-bit 모노 WAV, 이름 audio.wav),
    /// model, language, response_format=json, temperature=0, (문맥이 있으면) prompt. 응답 JSON의 "text"만 쓴다.
    /// 녹음 후 자막(작업 프로세스)과 실시간 자막이 함께 쓴다. HttpClient는 바깥에서 받는다(시험에서 가짜 처리기로 바꿈).
    /// </summary>
    public sealed class OpenAiTranscriber : ISpeechRecognizer
    {
        private readonly HttpClient _http;
        private readonly string _url, _model, _language, _apiKey;

        public OpenAiTranscriber(HttpClient http, string url, string model, string language, string apiKey)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _url = url ?? throw new ArgumentNullException(nameof(url));
            _model = string.IsNullOrWhiteSpace(model) ? "whisper-1" : model.Trim();
            _language = language;
            _apiKey = apiKey;
        }

        public string Target { get { return ApiEndpoint.HostOf(_url); } }

        public async Task<string> RecognizeAsync(float[] samples, int sampleRate, CancellationToken cancel, string prompt = null)
        {
            using (var form = new MultipartFormDataContent())
            using (var request = new HttpRequestMessage(HttpMethod.Post, _url) { Content = form })
            {
                var file = new ByteArrayContent(WavAudio.ToWav16(samples, sampleRate));
                file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                form.Add(file, "file", "audio.wav");
                form.Add(new StringContent(_model), "model");
                if (!string.IsNullOrEmpty(_language))
                    form.Add(new StringContent(_language), "language");
                form.Add(new StringContent("json"), "response_format");
                form.Add(new StringContent("0"), "temperature");
                // 앞 문맥(OpenAI·faster-whisper의 prompt = initial_prompt). 비어 있으면 필드를 넣지 않는다
                if (!string.IsNullOrWhiteSpace(prompt))
                    form.Add(new StringContent(prompt.Trim()), "prompt");
                // 키는 요청마다 붙인다(HttpClient를 여러 서버 설정이 함께 써도 섞이지 않게)
                if (!string.IsNullOrEmpty(_apiKey))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

                HttpResponseMessage response;
                try
                {
                    response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException)
                {
                    // 취소를 요청하지 않았는데 난 OperationCanceledException = 제한 시간 초과
                    throw new TranscriptionException("인식 서버에 연결하지 못했습니다(" + Target + "): "
                        + (ex is OperationCanceledException ? "제한 시간 초과" : ex.Message), null, ex);
                }
                using (response)
                {
                    string body = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new TranscriptionException("인식 서버가 오류를 돌려줬습니다(" + (int)response.StatusCode + "): " + Shorten(body), response.StatusCode);
                    try
                    {
                        using (var doc = JsonDocument.Parse(body))
                            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                                ? text.GetString() : "";
                    }
                    catch (JsonException ex)
                    {
                        throw new TranscriptionException("인식 서버 응답을 읽지 못했습니다(JSON 아님): " + Shorten(body), response.StatusCode, ex);
                    }
                }
            }
        }

        internal static string Shorten(string text)
        {
            text = (text ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
            return text.Length > 200 ? text.Substring(0, 200) + "…" : text;
        }
    }
}
