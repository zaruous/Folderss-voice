using System;
using System.Collections.Generic;
using System.Linq;

namespace FolderssVoice.Core
{
    /// <summary>
    /// 줄(말) 단위 화자 묶기. sherpa-onnx 화자 분리는 약 10초 조각마다 "조각 안 지역 화자"의 목소리를 뽑아 묶는데,
    /// 배경음이 깔린 드라마에서는 분할 모델(pyannote segmentation 3.0)이 화자가 바뀌는 곳을 못 잡아 한 조각에 두 사람이 섞이고,
    /// 결과가 목소리가 아니라 시간(앞·뒤 절반)으로 나뉘었다(2026-12-13 측정, docs/design.md "줄 단위 화자 묶기").
    /// 그래서 말소리 구간은 분할 모델 결과를 쓰되, 화자는 쉼으로 나눈 말 조각마다 목소리를 따로 뽑아 여기서 묶는다.
    /// WPF·sherpa 없음 — 목소리 뽑기는 작업 프로세스가, 묶기는 이 클래스가(단위 시험 대상).
    /// </summary>
    public static class SpeakerClustering
    {
        /// <summary>이보다 짧은 쉼은 같은 말 구간으로 붙인다(초).</summary>
        public const double JoinGap = 0.25;
        /// <summary>쉼 없이 긴 말 구간은 이 길이 이하 조각으로 나눈다(초) — 쉬지 않고 화자가 바뀌어도 잡게.</summary>
        public const double MaxPiece = 3.0;
        /// <summary>이보다 짧은 조각은 목소리를 믿기 어려워 묶기에서 빼고, 가까운 조각의 화자를 받는다(초).</summary>
        public const double MinEmbed = 0.5;

        /// <summary>
        /// 말소리 구간들(겹쳐도 됨) → 시각 순 말 조각. 겹치거나 <see cref="JoinGap"/>보다 가까운 구간은 붙이고,
        /// <see cref="MaxPiece"/>보다 긴 구간은 같은 길이로 나눈다.
        /// </summary>
        public static List<(double Start, double End)> MakePieces(IEnumerable<(double Start, double End)> speech)
        {
            var regions = new List<(double Start, double End)>();
            foreach (var s in speech.Where(s => s.End > s.Start).OrderBy(s => s.Start))
            {
                if (regions.Count > 0 && s.Start - regions[regions.Count - 1].End < JoinGap)
                    regions[regions.Count - 1] = (regions[regions.Count - 1].Start, Math.Max(regions[regions.Count - 1].End, s.End));
                else
                    regions.Add(s);
            }
            var pieces = new List<(double Start, double End)>();
            foreach (var r in regions)
            {
                int n = Math.Max(1, (int)Math.Ceiling((r.End - r.Start) / MaxPiece - 1e-9));
                double len = (r.End - r.Start) / n;
                for (int i = 0; i < n; i++)
                    pieces.Add((r.Start + i * len, i == n - 1 ? r.End : r.Start + (i + 1) * len));
            }
            return pieces;
        }

        /// <summary>
        /// 목소리(길이 1로 맞춘 벡터, 못 뽑은 조각은 null) → 조각마다 화자 번호(0부터, 처음 나온 순서).
        /// 평균 연결 병합: 가장 비슷한 두 무리를 합치기를 되풀이한다. 사람 수를 알면(<paramref name="speakers"/> &gt; 0) 그 수가 될 때까지,
        /// 모르면 두 무리의 평균 거리(1 - 코사인)가 <paramref name="threshold"/> 이상이 되면 멈춘다 — sherpa 문턱값과 같은 뜻(클수록 적은 사람).
        /// 못 뽑은 조각은 시각상 가장 가까운 조각의 화자를 받는다.
        /// </summary>
        public static int[] Cluster(IReadOnlyList<float[]> embeddings, IReadOnlyList<(double Start, double End)> pieces, int speakers, float threshold)
        {
            int n = embeddings.Count;
            var labels = new int[n];
            var valid = Enumerable.Range(0, n).Where(i => embeddings[i] != null).ToList();
            if (valid.Count == 0)
                return labels;          // 모두 한 사람
            // 무리: 조각 번호 목록. 무리 사이 평균 거리는 쌍별 거리 합 / (크기 곱)
            var dist = new double[n, n];
            foreach (int i in valid)
                foreach (int j in valid)
                    dist[i, j] = 1 - Dot(embeddings[i], embeddings[j]);
            var groups = valid.Select(i => new List<int> { i }).ToList();
            while (groups.Count > 1)
            {
                if (speakers > 0 && groups.Count <= speakers)
                    break;
                int bestA = -1, bestB = -1;
                double best = double.MaxValue;
                for (int a = 0; a < groups.Count; a++)
                    for (int b = a + 1; b < groups.Count; b++)
                    {
                        double sum = 0;
                        foreach (int i in groups[a])
                            foreach (int j in groups[b])
                                sum += dist[i, j];
                        double avg = sum / (groups[a].Count * groups[b].Count);
                        if (avg < best)
                        {
                            best = avg;
                            bestA = a;
                            bestB = b;
                        }
                    }
                if (speakers <= 0 && best >= threshold)
                    break;
                groups[bestA].AddRange(groups[bestB]);
                groups.RemoveAt(bestB);
            }
            // 번호는 처음 말한 순서로
            var order = groups.OrderBy(g => g.Min()).ToList();
            var assigned = new int[n];
            for (int i = 0; i < n; i++)
                assigned[i] = -1;
            for (int g = 0; g < order.Count; g++)
                foreach (int i in order[g])
                    assigned[i] = g;
            for (int i = 0; i < n; i++)
            {
                if (assigned[i] >= 0)
                {
                    labels[i] = assigned[i];
                    continue;
                }
                double mid = (pieces[i].Start + pieces[i].End) / 2;
                int near = valid.OrderBy(j => Math.Abs((pieces[j].Start + pieces[j].End) / 2 - mid)).First();
                labels[i] = assigned[near];
            }
            return labels;
        }

        /// <summary>
        /// 화자를 붙인 조각 → 줄. 같은 화자가 0.6초 안에 이어 말하면 한 줄로(최대 20초).
        /// <paramref name="overlaps"/>(분할 모델이 두 사람이 동시에 말한다고 본 구간)와 0.2초 넘게 겹치는 줄은 겹침 표시.
        /// </summary>
        public static List<TranscriptLine> BuildLines(IReadOnlyList<(double Start, double End)> pieces, IReadOnlyList<int> labels, IEnumerable<(double Start, double End)> overlaps)
        {
            var lines = new List<TranscriptLine>();
            for (int i = 0; i < pieces.Count; i++)
            {
                string speaker = labels[i].ToString(System.Globalization.CultureInfo.InvariantCulture);
                var last = lines.Count > 0 ? lines[lines.Count - 1] : null;
                if (last != null && last.Speaker == speaker && pieces[i].Start - last.End < 0.6 && pieces[i].End - last.Start <= 20)
                    last.End = Math.Max(last.End, pieces[i].End);
                else
                    lines.Add(new TranscriptLine { Start = pieces[i].Start, End = pieces[i].End, Speaker = speaker, Text = "" });
            }
            var over = overlaps.ToList();
            foreach (var line in lines)
                line.Overlap = over.Any(o => Math.Min(line.End, o.End) - Math.Max(line.Start, o.Start) > 0.2);
            return lines;
        }

        /// <summary>서로 다른 화자 구간끼리 겹치는 부분(분할 모델이 본 동시 발화).</summary>
        public static List<(double Start, double End)> Overlaps(IReadOnlyList<(double Start, double End, int Speaker)> turns)
        {
            var result = new List<(double Start, double End)>();
            for (int a = 0; a < turns.Count; a++)
                for (int b = a + 1; b < turns.Count; b++)
                {
                    if (turns[a].Speaker == turns[b].Speaker)
                        continue;
                    double s = Math.Max(turns[a].Start, turns[b].Start), e = Math.Min(turns[a].End, turns[b].End);
                    if (e > s)
                        result.Add((s, e));
                }
            return result;
        }

        private static double Dot(float[] a, float[] b)
        {
            double s = 0;
            for (int i = 0; i < a.Length && i < b.Length; i++)
                s += (double)a[i] * b[i];
            return s;
        }
    }
}
