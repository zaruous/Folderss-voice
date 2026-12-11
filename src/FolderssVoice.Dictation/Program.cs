using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FolderssVoice.Core;
using Windows.Globalization;
using Windows.Media.SpeechRecognition;

namespace FolderssVoice.Dictation
{
    /// <summary>
    /// 받아쓰기 작업 프로세스(Windows.Media.SpeechRecognition 연속 받아쓰기).
    ///   FolderssVoice.Dictation languages            → 설치된 받아쓰기 언어 한 줄 출력 후 끝
    ///   FolderssVoice.Dictation listen --lang ko-KR  → 표준 입력에 "stop"이 오거나 입력이 닫힐 때까지 듣고 글을 한 줄씩 출력
    /// 메시지 형식은 <see cref="DictationMessage"/>. 받아쓰기(자유 문장)는 Windows가 Microsoft 온라인 음성 인식으로 처리한다
    /// — Windows 설정의 "온라인 음성 인식"이 켜져 있어야 하고, 플러그인은 설정에서 허용한 경우에만 이 프로세스를 띄운다.
    /// Win+H(음성 입력)와 달리 조용해도 멈추지 않는다: 세션이 끝나면 [중지] 전까지 다시 시작한다.
    /// </summary>
    internal static class Program
    {
        private static readonly object OutLock = new object();
        private const int HResultPrivacy = unchecked((int)0x80045509);      // 온라인 음성 인식 동의 안 함
        private const int HResultAccessDenied = unchecked((int)0x80070005); // 마이크 접근 거부

        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.InputEncoding = new UTF8Encoding(false);
            try
            {
                if (args.Length >= 1 && args[0] == "languages")
                {
                    Send(ListLanguages());
                    return 0;
                }
                if (args.Length >= 3 && args[0] == "listen" && args[1] == "--lang")
                    return ListenAsync(args[2]).GetAwaiter().GetResult();
                Send(DictationMessage.MakeError(DictationMessage.CodeOther, "사용법: languages | listen --lang ko-KR", true));
                return 2;
            }
            catch (Exception ex)
            {
                Send(ToError(ex, true));
                return 1;
            }
        }

        private static DictationMessage ListLanguages()
        {
            return new DictationMessage
            {
                Type = DictationMessage.Languages,
                System = SpeechRecognizer.SystemSpeechLanguage?.LanguageTag,
                Items = SpeechRecognizer.SupportedTopicLanguages.Select(l => new DictationLanguage { Tag = l.LanguageTag, Name = l.DisplayName }).ToList()
            };
        }

        private static async Task<int> ListenAsync(string tag)
        {
            if (!SpeechRecognizer.SupportedTopicLanguages.Any(l => string.Equals(l.LanguageTag, tag, StringComparison.OrdinalIgnoreCase)))
            {
                string installed = string.Join(", ", SpeechRecognizer.SupportedTopicLanguages.Select(l => l.LanguageTag));
                Send(DictationMessage.MakeError(DictationMessage.CodeLanguage,
                    tag + " 음성 인식이 이 PC에 설치되어 있지 않습니다(설치된 언어: " + (installed.Length > 0 ? installed : "없음") + ").", true));
                return 1;
            }

            var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stdin = new Thread(() =>
            {
                try
                {
                    string line;
                    while ((line = Console.ReadLine()) != null && line.Trim() != "stop") { }
                }
                catch (Exception) { }
                stopped.TrySetResult(true);         // "stop" 또는 입력이 닫힘(플러그인이 끝남)
            }) { IsBackground = true };
            stdin.Start();

            using (var recognizer = new SpeechRecognizer(new Language(tag)))
            {
                recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "dictation"));
                var compiled = await recognizer.CompileConstraintsAsync();
                if (compiled.Status != SpeechRecognitionResultStatus.Success)
                {
                    Send(DictationMessage.MakeError(DictationMessage.CodeOther, "받아쓰기를 준비하지 못했습니다: " + compiled.Status, true));
                    return 1;
                }
                // 조용한 시간이 길어도 세션을 끝내지 않게(그래도 끝나면 아래에서 다시 시작한다)
                recognizer.ContinuousRecognitionSession.AutoStopSilenceTimeout = TimeSpan.FromHours(1);

                var ended = new SemaphoreSlim(0);
                SpeechRecognitionResultStatus lastStatus = SpeechRecognitionResultStatus.Success;
                recognizer.HypothesisGenerated += (s, e) => Send(new DictationMessage { Type = DictationMessage.Partial, Text = e.Hypothesis?.Text });
                recognizer.ContinuousRecognitionSession.ResultGenerated += (s, e) =>
                {
                    var r = e.Result;
                    if (r.Status == SpeechRecognitionResultStatus.Success && r.Confidence != SpeechRecognitionConfidence.Rejected && !string.IsNullOrWhiteSpace(r.Text))
                        Send(new DictationMessage { Type = DictationMessage.Final, Text = r.Text.Trim() });
                };
                recognizer.ContinuousRecognitionSession.Completed += (s, e) =>
                {
                    lastStatus = e.Status;
                    ended.Release();
                };

                int failures = 0;
                while (!stopped.Task.IsCompleted)
                {
                    try
                    {
                        await recognizer.ContinuousRecognitionSession.StartAsync();
                    }
                    catch (Exception ex)
                    {
                        Send(ToError(ex, true));
                        return 1;
                    }
                    Send(new DictationMessage { Type = DictationMessage.Ready });

                    var done = await Task.WhenAny(stopped.Task, ended.WaitAsync());
                    if (done == stopped.Task)
                    {
                        try { await recognizer.ContinuousRecognitionSession.StopAsync(); } catch (Exception) { }
                        break;
                    }
                    // 세션이 스스로 끝남: 사용자가 멈추지 않았으면 다시 시작한다(Win+H와 다른 점)
                    if (lastStatus == SpeechRecognitionResultStatus.Success || lastStatus == SpeechRecognitionResultStatus.TimeoutExceeded)
                        failures = 0;
                    else if (++failures >= 5)
                    {
                        Send(DictationMessage.MakeError(Code(lastStatus), "받아쓰기가 연달아 멈췄습니다(" + lastStatus + "). " + Hint(lastStatus), true));
                        return 1;
                    }
                    Send(new DictationMessage { Type = DictationMessage.State, Text = "다시 시작하는 중(" + lastStatus + ")" });
                    await Task.Delay(failures == 0 ? 0 : 1000 * failures);
                }
            }
            return 0;
        }

        private static string Code(SpeechRecognitionResultStatus status)
        {
            switch (status)
            {
                case SpeechRecognitionResultStatus.MicrophoneUnavailable: return DictationMessage.CodeMicrophone;
                case SpeechRecognitionResultStatus.TopicLanguageNotSupported:
                case SpeechRecognitionResultStatus.GrammarLanguageMismatch: return DictationMessage.CodeLanguage;
                default: return DictationMessage.CodeOther;
            }
        }

        private static string Hint(SpeechRecognitionResultStatus status)
        {
            switch (status)
            {
                case SpeechRecognitionResultStatus.NetworkFailure: return "인터넷 연결을 확인하세요(Windows 받아쓰기는 Microsoft 온라인 음성 인식을 씁니다).";
                case SpeechRecognitionResultStatus.MicrophoneUnavailable: return "마이크 연결과 Windows 마이크 개인 정보 설정을 확인하세요.";
                default: return "";
            }
        }

        private static DictationMessage ToError(Exception ex, bool fatal)
        {
            if (ex.HResult == HResultPrivacy)
                return DictationMessage.MakeError(DictationMessage.CodePrivacy, "Windows 설정 > 개인 정보 > 음성에서 '온라인 음성 인식'을 켜야 받아쓰기를 쓸 수 있습니다.", fatal);
            if (ex.HResult == HResultAccessDenied)
                return DictationMessage.MakeError(DictationMessage.CodeMicrophone, "Windows 설정 > 개인 정보 > 마이크에서 데스크톱 앱의 마이크 접근을 허용하세요.", fatal);
            return DictationMessage.MakeError(DictationMessage.CodeOther, ex.Message + " (0x" + ex.HResult.ToString("X8") + ")", fatal);
        }

        private static void Send(DictationMessage message)
        {
            lock (OutLock)
            {
                Console.Out.WriteLine(message.ToLine());
                Console.Out.Flush();
            }
        }
    }
}
