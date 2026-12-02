using System;
using System.Net.Http;
using System.Threading;
using FolderssVoice.Core;

namespace FolderssVoice.Worker
{
    /// <summary>녹음 후 자막에서 외부 서버로 받아쓰기. 요청 형식은 실시간 자막과 같은 <see cref="OpenAiTranscriber"/>를 쓴다.</summary>
    internal sealed class ApiRecognizer : Program.IRecognizer
    {
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        private readonly OpenAiTranscriber _client;

        public ApiRecognizer(string url, string model, string language, string apiKey)
        {
            _client = new OpenAiTranscriber(_http, url, model, language, apiKey);
        }

        public string Recognize(float[] samples, int sampleRate)
        {
            try
            {
                // 녹음 후 자막은 화자별 줄이라 앞 줄(다른 화자일 수 있음)을 문맥으로 넘기지 않는다
                return _client.RecognizeAsync(samples, sampleRate, CancellationToken.None, null).GetAwaiter().GetResult();
            }
            catch (TranscriptionException ex)
            {
                throw new InvalidOperationException(ex.Message, ex);
            }
        }

        public void Dispose() { _http.Dispose(); }
    }
}
