using System.Collections.Generic;
using System.Linq;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    /// <summary>줄 단위 화자 묶기: 말 조각 만들기, 평균 연결 병합(문턱값·사람 수), 못 뽑은 조각, 줄 합치기·겹침.</summary>
    public class SpeakerClusteringTests
    {
        private static float[] V(params float[] v)
        {
            double n = System.Math.Sqrt(v.Sum(x => (double)x * x));
            return v.Select(x => (float)(x / n)).ToArray();
        }

        [Fact]
        public void MakePieces_JoinsCloseAndOverlapping_SplitsLong()
        {
            var pieces = SpeakerClustering.MakePieces(new[] { (0.0, 1.0), (1.1, 2.0), (1.5, 1.8), (3.0, 10.0) });
            // 0~2(붙음), 3~10(7초 → 3조각, 3초 이하)
            Assert.Equal(4, pieces.Count);
            Assert.Equal((0.0, 2.0), pieces[0]);
            Assert.All(pieces.Skip(1), p => Assert.True(p.End - p.Start <= SpeakerClustering.MaxPiece + 1e-9));
            Assert.Equal(3.0, pieces[1].Start, 6);
            Assert.Equal(10.0, pieces[3].End, 6);
        }

        [Fact]
        public void Cluster_SeparatesTwoVoices_ByThreshold_NotByTime()
        {
            // 드라마 1처럼 A B A A B A — 시간으로 나누면 틀린다
            var a = V(1, 0.1f, 0); var a2 = V(0.9f, 0.2f, 0.1f); var b = V(0, 1, 0.2f); var b2 = V(0.1f, 0.9f, 0.1f);
            var emb = new List<float[]> { a, b, a2, a, b2, a2 };
            var pieces = Enumerable.Range(0, 6).Select(i => (i * 2.0, i * 2.0 + 1.5)).ToList();
            var labels = SpeakerClustering.Cluster(emb, pieces, 0, 0.6f);
            Assert.Equal(new[] { 0, 1, 0, 0, 1, 0 }, labels);
        }

        [Fact]
        public void Cluster_HighThreshold_MergesAll_FixedCount_StopsAtCount()
        {
            var emb = new List<float[]> { V(1, 0, 0), V(0, 1, 0), V(0, 0, 1) };
            var pieces = new List<(double, double)> { (0, 1), (2, 3), (4, 5) };
            Assert.Equal(new[] { 0, 0, 0 }, SpeakerClustering.Cluster(emb, pieces, 0, 1.5f));
            Assert.Equal(3, SpeakerClustering.Cluster(emb, pieces, 0, 0.5f).Distinct().Count());
            Assert.Equal(2, SpeakerClustering.Cluster(emb, pieces, 2, 0.5f).Distinct().Count());
        }

        [Fact]
        public void Cluster_ShortPieceWithoutEmbedding_TakesNearestSpeaker()
        {
            var emb = new List<float[]> { V(1, 0), null, V(0, 1) };
            var pieces = new List<(double, double)> { (0, 2), (2.1, 2.3), (5, 7) };
            var labels = SpeakerClustering.Cluster(emb, pieces, 0, 0.6f);
            Assert.Equal(new[] { 0, 0, 1 }, labels);
        }

        [Fact]
        public void BuildLines_MergesSameSpeaker_MarksOverlap()
        {
            var pieces = new List<(double, double)> { (0, 2), (2.3, 4), (5, 6), (6.2, 8) };
            var lines = SpeakerClustering.BuildLines(pieces, new[] { 0, 0, 1, 0 }, new[] { (5.5, 5.9) });
            Assert.Equal(3, lines.Count);
            Assert.Equal(4, lines[0].End, 6);
            Assert.Equal("1", lines[1].Speaker);
            Assert.True(lines[1].Overlap);
            Assert.False(lines[0].Overlap);
        }

        [Fact]
        public void Overlaps_OnlyBetweenDifferentSpeakers()
        {
            var o = SpeakerClustering.Overlaps(new List<(double, double, int)> { (0, 3, 0), (2, 4, 1), (2.5, 3.5, 0) });
            Assert.Equal(2, o.Count);       // (2~3: 0과 1), (2.5~3.5: 1과 0)
        }
    }
}
