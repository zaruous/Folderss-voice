using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    public sealed class ApiEndpointTests
    {
        [Theory]
        [InlineData("http://11.2.0.179:11800/v1", "http://11.2.0.179:11800/v1/audio/transcriptions")]
        [InlineData(" http://11.2.0.179:11800/v1/ ", "http://11.2.0.179:11800/v1/audio/transcriptions")]
        [InlineData("http://server:11800/v1/audio/transcriptions", "http://server:11800/v1/audio/transcriptions")]
        [InlineData("https://api.example.com/v1/AUDIO/Transcriptions/", "https://api.example.com/v1/AUDIO/Transcriptions")]
        [InlineData("http://server", "http://server/audio/transcriptions")]
        public void Normalize_Accepts(string input, string expected)
        {
            Assert.Equal(expected, ApiEndpoint.Normalize(input, out string problem));
            Assert.Null(problem);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("server:11800/v1")]
        [InlineData("ftp://server/v1")]
        [InlineData("file:///c:/x")]
        [InlineData("http://server/v1?key=abc")]
        [InlineData("http://user:pw@server/v1")]
        [InlineData("//server/v1")]
        public void Normalize_Rejects(string input)
        {
            Assert.Null(ApiEndpoint.Normalize(input, out string problem));
            Assert.False(string.IsNullOrEmpty(problem));
        }

        [Fact]
        public void HostOf_ShowsHostAndPort()
        {
            Assert.Equal("11.2.0.179:11800", ApiEndpoint.HostOf("http://11.2.0.179:11800/v1/audio/transcriptions"));
            Assert.Equal("api.example.com", ApiEndpoint.HostOf("https://api.example.com/v1/audio/transcriptions"));
        }

        [Fact]
        public void ApiChoice_NeedsOnlyDiarizationModels()
        {
            var api = ModelCatalog.Api("s1", "사내 Whisper", "http://s/v1/audio/transcriptions", " ", null);
            Assert.Equal("api:s1", api.Key);
            Assert.True(api.IsApi);
            Assert.Equal("whisper-1", api.ApiModel);
            Assert.Equal(new[] { ModelCatalog.Segmentation, ModelCatalog.Embedding }, ModelCatalog.Required(api));
            Assert.False(ModelCatalog.WhisperSmall.IsApi);
        }
    }
}
