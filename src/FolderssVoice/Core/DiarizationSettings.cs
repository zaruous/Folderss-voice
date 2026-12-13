using System;
using System.Collections.Generic;
using System.Globalization;

namespace FolderssVoice.Core
{
    /// <summary>
    /// 화자 분리 설정(설정 > 녹음기 > [화자 분리] 탭). 화자 분리는 받아쓰기 모델·서버와 무관하게 항상 이 PC의 작업 프로세스가 한다
    /// (pyannote segmentation 3.0으로 말소리 구간 + 3D-Speaker ERes2NetV2로 줄마다 목소리 → SpeakerClustering). 설정은 문자열 사전에 저장하고, 값이 없거나 잘못되면 기본값으로 본다.
    /// </summary>
    public static class DiarizationSettings
    {
        /// <summary>기본 화자 수(0=자동, 1~<see cref="MaxSpeakers"/>). [자막 만들기] 탭의 화자 수 콤보와 같은 키다.</summary>
        public const string SpeakerCountKey = "speakerCount";

        /// <summary>군집 문턱값(작업 프로세스 <c>--threshold</c>). 화자 수가 자동일 때만 쓰인다.</summary>
        public const string ThresholdKey = "diarization.threshold";

        public const int MaxSpeakers = 8;

        /// <summary>
        /// 문턱값 기본값. 작업 프로세스(<c>src/FolderssVoice.Worker/Program.cs</c>의 <c>DefaultThreshold</c>)와 같아야 한다
        /// — 바꿀 때 두 곳을 함께 고친다(<c>DiarizationSettingsTests.DefaultThreshold_MatchesWorker</c>가 확인).
        /// </summary>
        public const float DefaultThreshold = 0.6f;     // 줄 단위 묶기 + ERes2NetV2: 세 시험 녹음 모두 맞는 0.55~0.65의 가운데(2026-12-13)

        /// <summary>설정 창에서 고를 수 있는 범위와 간격. 클수록 적은 사람으로 묶인다.</summary>
        public const float MinThreshold = 0.30f, MaxThreshold = 0.90f, ThresholdStep = 0.05f;

        /// <summary>문턱값을 범위 안으로 넣고 간격(0.05)에 맞춘다. NaN·무한대는 기본값.</summary>
        public static float ClampThreshold(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return DefaultThreshold;
            double v = Math.Max(MinThreshold, Math.Min(MaxThreshold, value));
            v = Math.Round(v / ThresholdStep, MidpointRounding.AwayFromZero) * ThresholdStep;
            return (float)Math.Round(v, 2);
        }

        /// <summary>저장된 글 → 문턱값. 비었거나 숫자가 아니면 기본값, 범위 밖이면 끝값.</summary>
        public static float ParseThreshold(string raw)
        {
            return double.TryParse((raw ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                ? ClampThreshold(v) : DefaultThreshold;
        }

        /// <summary>설정 읽기 함수로 문턱값을 읽는다. 읽다가 예외가 나면 기본값.</summary>
        public static float Threshold(Func<string, string> getSetting)
        {
            try { return ParseThreshold(getSetting?.Invoke(ThresholdKey)); }
            catch (Exception) { return DefaultThreshold; }
        }

        /// <summary>저장·명령줄에 쓰는 표기("0.65", 문화권 무관).</summary>
        public static string Format(float threshold)
        {
            return ClampThreshold(threshold).ToString("0.00", CultureInfo.InvariantCulture);
        }

        /// <summary>저장된 글 → 화자 수(0=자동). 범위 밖·숫자가 아니면 자동.</summary>
        public static int ParseSpeakerCount(string raw)
        {
            return int.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0 && n <= MaxSpeakers ? n : 0;
        }

        public static int SpeakerCount(Func<string, string> getSetting)
        {
            try { return ParseSpeakerCount(getSetting?.Invoke(SpeakerCountKey)); }
            catch (Exception) { return 0; }
        }

        /// <summary>작업 프로세스에 넘길 화자 분리 인수. 사람 수를 정하면 작업 프로세스가 문턱값을 쓰지 않지만 늘 함께 넘긴다.</summary>
        public static IEnumerable<string> WorkerArguments(int speakers, float threshold)
        {
            return new[]
            {
                "--speakers", Math.Max(0, speakers).ToString(CultureInfo.InvariantCulture),
                "--threshold", Format(threshold)
            };
        }
    }
}
