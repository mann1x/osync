using System.Text;
using System.Text.Json;
using FluentAssertions;

namespace osync.Tests.UnitTests;

public class ModelParametersTests
{
    private static ModelParameters.Definition Def(string name) => ModelParameters.Find(name)!;

    [Fact]
    public void FromShow_ReadsNumbersStringsAndEveryStop()
    {
        var parameters = ModelParameters.FromShow(
            "num_ctx                        32768\ntemperature                    0.6\nstop                           \"<|im_end|>\"\nstop                           \"User:\"\nthink_budget                   \"high\"");
        parameters["num_ctx"].Should().Be(32768L);
        parameters["temperature"].Should().Be(0.6);
        parameters["think_budget"].Should().Be("high");
        parameters["stop"].Should().BeEquivalentTo(new List<object> { "<|im_end|>", "User:" });
    }

    [Fact]
    public void FromShow_NoParameters_IsEmpty() =>
        ModelParameters.FromShow(null).Should().BeEmpty();

    [Theory]
    [InlineData("num_ctx", "32768", 32768L)]
    [InlineData("seed", "-1", -1L)]
    [InlineData("temperature", "0.7", 0.7)]
    [InlineData("use_mmap", "off", false)]
    [InlineData("think_budget", "8192", 8192L)]
    [InlineData("think_budget", "High", "high")]
    [InlineData("think_budget", "xhigh", "xhigh")]
    [InlineData("think_budget_message", "Answer now.", "Answer now.")]
    public void TryParse_AcceptsValidValues(string name, string text, object expected)
    {
        ModelParameters.TryParse(Def(name), text, out var value, out _).Should().BeTrue();
        value.Should().Be(expected);
    }

    [Theory]
    [InlineData("num_ctx", "32k")]
    [InlineData("num_ctx", "1.5")]
    [InlineData("temperature", "0,7")]
    [InlineData("use_mmap", "maybe")]
    [InlineData("think_budget", "0")]
    [InlineData("think_budget", "huge")]
    [InlineData("stop", "\"open")]
    public void TryParse_RefusesInvalidValues_WithAReason(string name, string text)
    {
        ModelParameters.TryParse(Def(name), text, out _, out var error).Should().BeFalse();
        error.Should().NotBeEmpty();
    }

    [Fact]
    public void TryParse_Empty_MeansRemove()
    {
        ModelParameters.TryParse(Def("num_ctx"), "  ", out var value, out _).Should().BeTrue();
        value.Should().BeNull();
    }

    [Fact]
    public void Stop_RoundTripsThroughTheField()
    {
        ModelParameters.TryParse(Def("stop"), "\"<|im_end|>\" \"User: \" plain", out var value, out _).Should().BeTrue();
        value.Should().BeEquivalentTo(new List<string> { "<|im_end|>", "User: ", "plain" });
        var text = ModelParameters.Format(value);
        text.Should().Be("<|im_end|> \"User: \" plain");
        ModelParameters.TryParse(Def("stop"), text, out var again, out _).Should().BeTrue();
        again.Should().BeEquivalentTo(value);
    }

    [Fact]
    public void For_LeavesXOllamaParametersOutOnOllama()
    {
        ModelParameters.For(false).Select(d => d.Name).Should().Contain("num_ctx").And.NotContain("think_budget");
        ModelParameters.For(true).Select(d => d.Name).Should().Contain(new[] { "think_budget", "think_budget_message" });
        ModelParameters.All.Select(d => d.Name).Should().NotContain("typical_p").And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void Changes_KeepsOnlyRealChanges()
    {
        var current = new Dictionary<string, object> { ["num_ctx"] = 4096L, ["temperature"] = 0.7 };
        var edits = new Dictionary<string, object?>
        {
            ["num_ctx"] = 32768L,        // changed
            ["temperature"] = 0.7,       // same value
            ["top_k"] = 20L,             // added
            ["min_p"] = null,            // removing what is not set: nothing
        };
        ModelParameters.Changes(current, edits).Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["num_ctx"] = 32768L, ["top_k"] = 20L
        });
        ModelParameters.Changes(current, new Dictionary<string, object?> { ["temperature"] = null })
            .Should().ContainKey("temperature");
    }

    [Fact]
    public void MergeRequest_CreatesFromTheModelWithOnlyTheChanges()
    {
        var request = ModelParameters.MergeRequest("qwen3:8b-ctx32k", "qwen3:8b", new Dictionary<string, object?> { ["num_ctx"] = 32768L });
        JsonSerializer.Serialize(request).Should().Be(
            """{"model":"qwen3:8b-ctx32k","from":"qwen3:8b","parameters":{"num_ctx":32768},"stream":false}""");
    }

    [Fact]
    public void MergeRequest_RefusesARemoval() =>
        FluentActions.Invoking(() => ModelParameters.MergeRequest("a", "b", new Dictionary<string, object?> { ["num_ctx"] = null }))
            .Should().Throw<InvalidOperationException>();

    [Fact]
    public void RebuildRequest_KeepsEveryPart_AndSetsExactlyTheParameters()
    {
        var blobs = new Dictionary<string, string>
        {
            ["sha256:t"] = "{{ .Prompt }}",
            ["sha256:p"] = """{"num_ctx":4096,"temperature":0.7}"""
        };
        var manifest = Encoding.UTF8.GetBytes("""
            {"schemaVersion":2,"layers":[
              {"mediaType":"application/vnd.ollama.image.model","digest":"sha256:m","size":100},
              {"mediaType":"application/vnd.ollama.image.template","digest":"sha256:t","size":13},
              {"mediaType":"application/vnd.ollama.image.params","digest":"sha256:p","size":30}]}
            """);
        byte[]? Read(string digest) => blobs.TryGetValue(digest, out var text) ? Encoding.UTF8.GetBytes(text) : null;

        var request = ModelParameters.RebuildRequest("m:new", manifest, Read, null,
            new Dictionary<string, object> { ["num_ctx"] = 4096L });
        request["template"].Should().Be("{{ .Prompt }}");
        request["files"].Should().BeEquivalentTo(new Dictionary<string, string> { ["model.gguf"] = "sha256:m" });
        JsonSerializer.Serialize(request["parameters"]).Should().Be("""{"num_ctx":4096}""");

        ModelParameters.RebuildRequest("m:new", manifest, Read, null, new Dictionary<string, object>())
            .Should().NotContainKey("parameters");
    }

    [Theory]
    [InlineData("qwen3:8b", "num_ctx", 32768L, "qwen3:8b-ctx32k")]
    [InlineData("qwen3", "num_ctx", 40000L, "qwen3:latest-ctx40000")]
    [InlineData("hf.co/user/model:Q4_K_M", "num_ctx", 8192L, "hf.co/user/model:Q4_K_M-ctx8k")]
    [InlineData("myhost:5000/ns/model", "think_budget", "high", "myhost:5000/ns/model:latest-think-high")]
    [InlineData("qwen3:8b", "temperature", 0.2, "qwen3:8b-custom")]
    public void SuggestName_SaysWhatChanged(string source, string name, object value, string expected) =>
        ModelParameters.SuggestName(source, new Dictionary<string, object?> { [name] = value }).Should().Be(expected);

    [Theory]
    [InlineData("qwen3:8b-ctx32k", true)]
    [InlineData("user/model:v1.2", true)]
    [InlineData("", false)]
    [InlineData("qwen3 8b", false)]
    [InlineData("qwen3:-bad", false)]
    [InlineData("qwen3:", false)]
    public void NameError_AcceptsOnlyValidNames(string name, bool valid) =>
        (ModelParameters.NameError(name) == null).Should().Be(valid);

    [Fact]
    public void SameModel_IgnoresTheDefaultTag() =>
        ModelParameters.SameModel("qwen3", "qwen3:latest").Should().BeTrue();

    [Fact]
    public void DefinitionOf_UnknownParameter_FollowsItsValue()
    {
        ModelParameters.DefinitionOf("mirostat", 2L).Kind.Should().Be(ModelParameters.Kind.Int);
        ModelParameters.DefinitionOf("tfs_z", 1.0).Kind.Should().Be(ModelParameters.Kind.Float);
        ModelParameters.DefinitionOf("num_ctx", null).Should().BeSameAs(ModelParameters.Find("num_ctx"));
    }

    [Fact]
    public void ServerManifest_OnlyWhenTheDigestMatches()
    {
        var dir = Directory.CreateTempSubdirectory("osync-params").FullName;
        try
        {
            var manifestDir = Path.Combine(dir, "manifests", "registry.ollama.ai", "library", "m");
            Directory.CreateDirectory(manifestDir);
            var bytes = Encoding.UTF8.GetBytes("""{"schemaVersion":2,"layers":[]}""");
            File.WriteAllBytes(Path.Combine(manifestDir, "latest"), bytes);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

            ModelParameters.ServerManifest(dir, "m:latest", digest).Should().Equal(bytes);
            ModelParameters.ServerManifest(dir, "m:latest", "sha256:" + digest).Should().Equal(bytes);
            ModelParameters.ServerManifest(dir, "m:latest", digest[..12]).Should().Equal(bytes);
            ModelParameters.ServerManifest(dir, "m:latest", new string('0', 64)).Should().BeNull();
            ModelParameters.ServerManifest(dir, "other:latest", digest).Should().BeNull();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Describe_ListsChangesInTableOrder() =>
        ModelParameters.Describe(new Dictionary<string, object?> { ["temperature"] = null, ["num_ctx"] = 32768L })
            .Should().Be("num_ctx 32768, temperature removed");

    [Fact]
    public void Wrap_SplitsAtSpaces() =>
        ManageUI.Wrap("one two three four", 9).Should().Equal("one two", "three", "four");
}
