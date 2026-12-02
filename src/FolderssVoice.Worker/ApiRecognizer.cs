using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using FolderssVoice.Core;

namespace FolderssVoice.Worker
{
    /// <summary>
    /// OpenAI 호환 음성 인식 서버(POST …/audio/transcriptions, multipart)로 소리 조각을 보내 글을 받는다.
    /// 보내는 필드: file(16 kHz 모노 WAV), model, language, response_format=json, temperature=0. 응답의 "text"만 쓴다.
    /// </summary>
    internal sealed class ApiRecognizer : Program.IRecognizer
    {
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        private readonly string _url, _model, _language;

        public ApiRecognizer(string url, string model, string language, string apiKey)
        {
            _url = url;
            _model = model;
            _language = language;
            if (!string.IsNullOrEmpty(apiKey))
                _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        public string Recognize(float[] samples, int sampleRate)
        {
            using (var form = new MultipartFormDataContent())
            {
                var file = new ByteArrayContent(Wav(samples, sampleRate));
                file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                form.Add(file, "file", "audio.wav");
                form.Add(new StringContent(_model), "model");
                if (!string.IsNullOrEmpty(_language))
                    form.Add(new StringContent(_language), "language");
                form.Add(new StringContent("json"), "response_format");
                form.Add(new StringContent("0"), "temperature");
                HttpResponseMessage response;
                try
                {
                    response = _http.PostAsync(_url, form).GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException)
                {
                    throw new InvalidOperationException("인식 서버에 연결하지 못했습니다(" + ApiEndpoint.HostOf(_url) + "): " + ex.Message);
                }
                using (response)
                {
                    string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (!response.IsSuccessStatusCode)
                        throw new InvalidOperationException("인식 서버가 오류를 돌려줬습니다(" + (int)response.StatusCode + "): " + Shorten(body));
                    try
                    {
                        using (var doc = JsonDocument.Parse(body))
                            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("text", out var text) ? text.GetString() : "";
                    }
                    catch (JsonException)
                    {
                        throw new InvalidOperationException("인식 서버 응답을 읽지 못했습니다(JSON 아님): " + Shorten(body));
                    }
                }
            }
        }

        private static string Shorten(string text)
        {
            text = (text ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
            return text.Length > 200 ? text.Substring(0, 200) + "…" : text;
        }

        private static byte[] Wav(float[] samples, int sampleRate)
        {
            using (var s = new MemoryStream(44 + samples.Length * 2))
            {
                WavRecorder.WriteHeader(s, sampleRate, (long)samples.Length * 2);
                var w = new BinaryWriter(s);
                foreach (float v in samples)
                    w.Write((short)Math.Round(Math.Max(-1f, Math.Min(1f, v)) * 32767f));
                w.Flush();
                return s.ToArray();
            }
        }

        public void Dispose() { _http.Dispose(); }
    }
}
