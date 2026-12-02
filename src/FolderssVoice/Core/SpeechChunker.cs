using System;
using System.Collections.Generic;

namespace FolderssVoice.Core
{
    public sealed class SpeechChunkerOptions
    {
        /// <summary>판정 단위(ms).</summary>
        public int FrameMs { get; set; } = 20;
        /// <summary>말 시작: 잡음 바닥보다 이만큼(dB) 큰 프레임이 <see cref="StartFrames"/>개 이어질 때.</summary>
        public double StartAboveNoiseDb { get; set; } = 10;
        /// <summary>말 계속: 잡음 바닥보다 이만큼(dB) 큰 프레임은 말로 본다(시작보다 낮게 — 말끝의 약한 소리를 놓치지 않게).</summary>
        public double KeepAboveNoiseDb { get; set; } = 4;
        /// <summary>이보다 작은 소리(dBFS)는 잡음 바닥과 상관없이 말로 보지 않는다(아주 조용한 방에서 숨소리 등).</summary>
        public double MinSpeechLevelDb { get; set; } = -50;
        public int StartFrames { get; set; } = 3;
        /// <summary>말이 아닌 프레임이 이만큼(ms) 이어지면 말이 끝난 것으로 본다(말 중간 쉼은 넘긴다).</summary>
        public int HangoverMs { get; set; } = 800;
        /// <summary>말 시작 앞에 붙이는 여유(ms) — 첫 자음이 잘리지 않게.</summary>
        public int PreRollMs { get; set; } = 500;
        /// <summary>마지막 말 프레임 뒤에 붙이는 여유(ms).</summary>
        public int TailMs { get; set; } = 300;
        /// <summary>말 부분이 이보다 짧은(ms) 조각은 버린다(기침·책상 소리 — 인식기가 없는 말을 지어내기 쉽다).</summary>
        public int MinSpeechMs { get; set; } = 400;
        /// <summary>
        /// 이보다 짧은(ms) 조각은 바로 내보내지 않고 들고 있다가, <see cref="MaxMergeWaitMs"/> 안에 다음 말이 시작되면 사이 쉼까지
        /// 이어 붙여 한 조각으로 만든다. Whisper는 2초 안팎의 짧은 조각에서 없는 말을 지어내기 쉽고("다음 영상에서 만나요."),
        /// 문장 중간에서 끊긴 조각은 낱말이 바뀌기 쉽다. 0이면 합치지 않는다.
        /// </summary>
        public int MinChunkMs { get; set; } = 3000;
        /// <summary>짧은 조각을 들고 기다리는 최대 시간(ms). 그동안 말이 없으면 짧아도 내보낸다(혼자 하는 짧은 말이 끝없이 밀리지 않게).</summary>
        public int MaxMergeWaitMs { get; set; } = 2500;
        /// <summary>한 조각의 최대 길이(ms). 넘으면 강제로 끊는다(쉬지 않고 길게 말할 때 지연이 끝없이 늘지 않게).</summary>
        public int MaxChunkMs { get; set; } = 12000;
        /// <summary>강제로 끊을 때 최대 길이 직전 이만큼(ms) 안에서 가장 조용한 프레임을 찾아 거기서 끊는다(낱말 사이 쉼). 0이면 최대 길이에서 바로.</summary>
        public int SplitSearchMs { get; set; } = 4000;
        /// <summary>
        /// 잡음 바닥 = 최근 이 시간(ms) 동안 프레임 크기의 최솟값. 말에는 낱말 사이 쉼이 있어 최솟값이 잡음 쪽에 남고,
        /// 선풍기처럼 계속되는 소리는 이 시간이 지나면 바닥이 된다(그 뒤로는 말로 잡히지 않는다).
        /// </summary>
        public int NoiseWindowMs { get; set; } = 5000;
    }

    /// <summary>말 구간 하나. 샘플레이트는 <see cref="SpeechChunker"/>에 준 값.</summary>
    public sealed class SpeechChunk
    {
        /// <summary>청크 시작이 입력 처음부터 몇 번째 샘플인가.</summary>
        public long StartSample { get; set; }
        public float[] Samples { get; set; }
        /// <summary>최대 길이에 걸려 강제로 끊은 조각(말이 아직 이어지는 중).</summary>
        public bool Forced { get; set; }
    }

    /// <summary>
    /// 에너지 기반 말 구간 나누기(VAD). 모델 없이 프레임 RMS를 적응형 잡음 바닥과 비교한다.
    /// - 잡음 바닥: 최근 5초 프레임 크기의 최솟값(최소 통계). 말 중간의 쉼에서 잡음 크기가 드러나고,
    ///   선풍기처럼 계속되는 소리는 5초 뒤 바닥이 된다. 쉬지 않는 일정한 소리(긴 삐 소리 등)도 5초 뒤에는 말이 아닌 것으로 본다.
    /// - 시작: 바닥 + 10 dB(그리고 −50 dBFS) 넘는 프레임 3개 연속. 앞에 500 ms 여유.
    /// - 끝: 바닥 + 4 dB 아래가 800 ms 이어짐. 마지막 말 프레임 뒤 300 ms까지.
    /// - 말 부분이 400 ms 미만이면 버린다.
    /// - 3초보다 짧은 조각은 들고 있다가 2.5초 안에 다음 말이 시작되면 그 조각을 다시 열어 이어 간다(사이 쉼 포함, 시작 샘플은 첫 말 기준).
    ///   2.5초 동안 말이 없으면 짧아도 내보낸다.
    /// - 12초를 넘으면 직전 4초 안의 가장 조용한 곳에서 끊는다(합친 조각도 같음).
    /// 한 스레드에서만 부른다. 정확한 말소리 판별이 아니라 "소리가 커졌다 작아졌다"만 본다 — 음악·TV 소리도 말로 잡힌다.
    /// </summary>
    public sealed class SpeechChunker
    {
        private readonly SpeechChunkerOptions _o;
        private readonly int _frameLen, _preRoll, _tail, _hangoverFrames, _minSpeech, _maxChunk, _splitSearchFrames;
        private readonly List<double> _chunkFrameDb = new List<double>();   // 지금 조각의 프레임 크기(강제 분할 지점 찾기)
        private long _chunkFramesStart;                                       // _chunkFrameDb[0] 프레임의 시작 샘플
        private readonly double[] _history;       // 최근 프레임 크기(dB) — 잡음 바닥 계산용 고리
        private int _historyCount, _historyPos;
        private readonly float[] _frame;
        private int _frameFill;
        private long _frameIndex;                 // 처리한 프레임 수
        // 보관 중인 소리: _bufferStart 샘플부터. 말이 아닐 때는 여유 길이만 남긴다.
        private readonly List<float> _buffer = new List<float>();
        private long _bufferStart;
        private bool _inSpeech;
        private long _chunkStart;                 // 지금 조각의 시작 샘플
        private long _lastVoicedEnd;              // 마지막 말 프레임의 끝 샘플
        private long _voicedSamples;              // 지금 조각에서 말로 본 샘플 수
        private int _loudRun, _quietRun;
        private bool _continuation;               // 강제로 끊은 뒤 이어지는 조각(짧아도 버리지 않는다 — 말 끝부분이다)
        // 들고 있는 짧은 조각: [_chunkStart, _heldEnd). 다음 말이 오면 다시 열고, 기다림이 끝나면 내보낸다
        private bool _holding;
        private long _heldEnd;
        private readonly int _minChunk, _maxMergeWait;

        public SpeechChunker(int sampleRate, SpeechChunkerOptions options = null)
        {
            if (sampleRate <= 0)
                throw new ArgumentOutOfRangeException(nameof(sampleRate));
            _o = options ?? new SpeechChunkerOptions();
            SampleRate = sampleRate;
            _frameLen = Math.Max(1, sampleRate * _o.FrameMs / 1000);
            _preRoll = sampleRate * _o.PreRollMs / 1000;
            _tail = sampleRate * _o.TailMs / 1000;
            _hangoverFrames = Math.Max(1, _o.HangoverMs / _o.FrameMs);
            _minSpeech = sampleRate * _o.MinSpeechMs / 1000;
            _maxChunk = Math.Max(_frameLen, sampleRate * _o.MaxChunkMs / 1000);
            _splitSearchFrames = Math.Max(0, _o.SplitSearchMs / _o.FrameMs);
            _minChunk = Math.Max(0, sampleRate * _o.MinChunkMs / 1000);
            _maxMergeWait = Math.Max(0, sampleRate * _o.MaxMergeWaitMs / 1000);
            _history = new double[Math.Max(1, _o.NoiseWindowMs / _o.FrameMs)];
            _frame = new float[_frameLen];
        }

        public int SampleRate { get; }
        /// <summary>지금 추정한 잡음 바닥(dBFS).</summary>
        public double NoiseFloorDb { get; private set; } = -70;
        public bool InSpeech { get { return _inSpeech; } }
        /// <summary>넣은 샘플 수.</summary>
        public long SamplesIn { get { return _frameIndex * _frameLen + _frameFill; } }

        public void Add(float[] samples, int count, Action<SpeechChunk> emit)
        {
            for (int i = 0; i < count; i++)
            {
                _frame[_frameFill++] = samples[i];
                _buffer.Add(samples[i]);
                if (_frameFill == _frameLen)
                {
                    ProcessFrame(emit);
                    _frameFill = 0;
                }
            }
        }

        /// <summary>입력이 끝남: 말하는 중이었으면 그 조각을 내보낸다(짧으면 버림).</summary>
        public void Flush(Action<SpeechChunk> emit)
        {
            // 입력이 끝났으므로 짧아도 들고 있지 않고 내보낸다
            if (_inSpeech)
                Finish(Math.Min(_lastVoicedEnd + _tail, _bufferStart + _buffer.Count), emit, false, true);
            else if (_holding)
                EmitHeld(emit);
            _inSpeech = false;
            _loudRun = _quietRun = 0;
            TrimTo(_bufferStart + _buffer.Count);
        }

        private void ProcessFrame(Action<SpeechChunk> emit)
        {
            double sum = 0;
            for (int i = 0; i < _frameLen; i++)
                sum += (double)_frame[i] * _frame[i];
            double db = AudioMath.ToDb(Math.Sqrt(sum / _frameLen));
            long frameStart = _frameIndex * _frameLen, frameEnd = frameStart + _frameLen;
            _frameIndex++;

            UpdateFloor(db);

            if (!_inSpeech)
            {
                bool loud = db > Math.Max(NoiseFloorDb + _o.StartAboveNoiseDb, _o.MinSpeechLevelDb);
                if (loud)
                {
                    _loudRun++;
                    if (_loudRun >= _o.StartFrames)
                    {
                        long firstLoud = frameEnd - (long)_loudRun * _frameLen;
                        _inSpeech = true;
                        _lastVoicedEnd = frameEnd;
                        _quietRun = 0;
                        if (_holding)
                        {
                            // 들고 있던 짧은 조각을 다시 연다: 시작은 그대로(첫 말 기준), 사이 쉼과 프레임 기록도 이어서
                            _holding = false;
                            _voicedSamples += (long)_loudRun * _frameLen;
                        }
                        else
                        {
                            _chunkStart = Math.Max(_bufferStart, firstLoud - _preRoll);
                            _voicedSamples = (long)_loudRun * _frameLen;
                            _continuation = false;
                            _chunkFrameDb.Clear();
                            _chunkFramesStart = frameEnd;
                        }
                    }
                }
                else
                    _loudRun = 0;
                if (_holding)
                {
                    _chunkFrameDb.Add(db);          // 쉼도 조각의 일부 — 강제로 끊을 곳을 찾을 때 쓴다
                    if (frameEnd - _heldEnd >= _maxMergeWait)
                        EmitHeld(emit);              // 기다려도 말이 없다 — 짧아도 내보낸다
                }
                if (!_inSpeech && !_holding)
                    TrimTo(frameEnd - _preRoll - (long)_o.StartFrames * _frameLen);
                return;
            }

            if (_chunkFrameDb.Count == 0)
                _chunkFramesStart = frameStart;
            _chunkFrameDb.Add(db);
            bool voiced = db > Math.Max(NoiseFloorDb + _o.KeepAboveNoiseDb, _o.MinSpeechLevelDb - 6);
            if (voiced)
            {
                _quietRun = 0;
                _lastVoicedEnd = frameEnd;
                _voicedSamples += _frameLen;
            }
            else
                _quietRun++;

            if (_quietRun >= _hangoverFrames)
            {
                Finish(Math.Min(_lastVoicedEnd + _tail, frameEnd), emit, false, false);
                _inSpeech = false;
                _loudRun = 0;
                if (!_holding)
                    TrimTo(frameEnd - _preRoll - (long)_o.StartFrames * _frameLen);
                return;
            }
            if (frameEnd - _chunkStart >= _maxChunk)
            {
                // 강제로 끊고 말은 이어지는 것으로 본다(다음 조각은 끊은 곳에서 빈틈 없이 이어 시작).
                // 끊는 곳: 최근 SplitSearchMs 안에서 가장 조용한 프레임의 가운데 — 낱말 한가운데를 자르지 않게
                long cut = frameEnd;
                int last = _chunkFrameDb.Count - 1, first = Math.Max(0, last - _splitSearchFrames + 1);
                if (_splitSearchFrames > 0 && last > 0)
                {
                    int quietest = last;
                    for (int i = last; i >= first; i--)
                        if (_chunkFrameDb[i] < _chunkFrameDb[quietest])
                            quietest = i;
                    cut = Math.Max(_chunkStart + _frameLen, _chunkFramesStart + (long)quietest * _frameLen + _frameLen / 2);
                }
                Finish(cut, emit, true, true);
                // 끊은 곳 뒤의 프레임 기록은 다음 조각으로 넘긴다
                int keepFrom = (int)Math.Min(_chunkFrameDb.Count, Math.Max(0, (cut - _chunkFramesStart) / _frameLen));
                _chunkFrameDb.RemoveRange(0, keepFrom);
                _chunkFramesStart += (long)keepFrom * _frameLen;
                _chunkStart = cut;
                _voicedSamples = Math.Max(0, frameEnd - cut);
                _continuation = true;
            }
        }

        private void UpdateFloor(double db)
        {
            _history[_historyPos] = Math.Max(db, -100);
            _historyPos = (_historyPos + 1) % _history.Length;
            if (_historyCount < _history.Length)
                _historyCount++;
            double min = double.MaxValue;
            for (int i = 0; i < _historyCount; i++)
                if (_history[i] < min)
                    min = _history[i];
            NoiseFloorDb = min;
        }

        /// <summary>
        /// 조각 [_chunkStart, end)를 끝낸다. 말이 너무 적으면 버리고, <paramref name="final"/>이 아니고 <see cref="SpeechChunkerOptions.MinChunkMs"/>보다
        /// 짧으면 내보내지 않고 들고 있는다(다음 말과 합칠 수 있게).
        /// </summary>
        private void Finish(long end, Action<SpeechChunk> emit, bool forced, bool final)
        {
            long start = Math.Max(_chunkStart, _bufferStart);
            end = Math.Min(end, _bufferStart + _buffer.Count);
            bool keep = end > start && (forced || _voicedSamples >= _minSpeech || (_continuation && _voicedSamples > 0));
            if (keep && !final && end - start < _minChunk && _maxMergeWait > 0)
            {
                _holding = true;
                _heldEnd = end;
                return;
            }
            if (keep)
            {
                var samples = _buffer.GetRange((int)(start - _bufferStart), (int)(end - start)).ToArray();
                emit(new SpeechChunk { StartSample = start, Samples = samples, Forced = forced });
            }
            if (forced)
                TrimTo(end);
        }

        /// <summary>들고 있던 짧은 조각을 그대로 내보낸다(뒤 쉼은 넣지 않음).</summary>
        private void EmitHeld(Action<SpeechChunk> emit)
        {
            _holding = false;
            long start = Math.Max(_chunkStart, _bufferStart), end = Math.Min(_heldEnd, _bufferStart + _buffer.Count);
            if (end > start)
                emit(new SpeechChunk { StartSample = start, Samples = _buffer.GetRange((int)(start - _bufferStart), (int)(end - start)).ToArray() });
        }

        /// <summary><paramref name="keepFrom"/> 샘플 앞은 버린다.</summary>
        private void TrimTo(long keepFrom)
        {
            long drop = Math.Min(keepFrom - _bufferStart, _buffer.Count);
            if (drop <= 0)
                return;
            _buffer.RemoveRange(0, (int)drop);
            _bufferStart += drop;
        }
    }
}
