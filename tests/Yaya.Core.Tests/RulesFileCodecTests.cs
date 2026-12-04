using System.Text.Json;
using Yaya.Core.Monitoring;

namespace Yaya.Core.Tests;

public class RulesFileCodecTests
{
    private static string WithRules(params string[] entries) =>
        $$"""{"version":1,"rules":[{{string.Join(",", entries)}}]}""";

    private static string Entry(string id, string value) => JsonSerializer.Serialize(new { id, value });

    [Fact]
    public void Decode_缺少规则列表_成功读为空列表()
    {
        var result = RulesFileCodec.Decode("""{"version":1}""");
        Assert.Equal(RulesFileStatus.Success, result.Status);
        Assert.Empty(result.Rules);
    }

    [Fact]
    public void Decode_夹有未知枚举_只丢弃坏条目()
    {
        var result = RulesFileCodec.Decode(WithRules(Entry("a", "good-before"),
            """{"id":"bad","value":"bad","category":"Study2"}""", Entry("c", "good-after")));
        Assert.Equal(RulesFileStatus.Success, result.Status);
        Assert.Equal(1, result.DroppedCount);
        Assert.Equal(new[] { "a", "c" }, result.Rules.Select(r => r.Id));
    }

    [Theory]
    [InlineData('x', 129)]
    [InlineData(' ', 3)]
    public void Decode_值超长或全空白_丢弃该条(char fill, int length)
    {
        var result = RulesFileCodec.Decode(WithRules(Entry("bad", new string(fill, length)), Entry("ok", "a")));
        Assert.Equal(RulesFileStatus.Success, result.Status);
        Assert.Equal("ok", Assert.Single(result.Rules).Id);
        Assert.Equal(1, result.DroppedCount);
    }

    [Fact]
    public void Decode_重复标识_保留顺序且可按原格式往返()
    {
        const string json = """
            {"RULES":[
              {"ID":"same","Target":"Title","match":"Contains","value":"课程","category":"Utility"},
              {"id":"same","target":"Process","match":"Exact","value":"qq","category":"Ignore","enabled":false}]}
            """;
        var result = RulesFileCodec.Decode(json);
        Assert.Equal(RulesFileStatus.Success, result.Status);
        var expected = new[]
        {
            new CategoryRule("same", RuleTarget.Title, RuleMatch.Contains, "课程", RuleCategory.Utility, true, true),
            new CategoryRule("same", RuleTarget.Process, RuleMatch.Exact, "qq", RuleCategory.Ignore, false, false),
        };
        Assert.Equal(expected, result.Rules);

        var encoded = RulesFileCodec.Encode(result.Rules);
        using var document = JsonDocument.Parse(encoded);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        var first = root.GetProperty("rules")[0];
        Assert.Equal(new[] { "browserOnly", "category", "enabled", "id", "match", "target", "value" },
            first.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("Title", first.GetProperty("target").GetString());
        Assert.Equal("Contains", first.GetProperty("match").GetString());
        Assert.Equal("Utility", first.GetProperty("category").GetString());
        Assert.Equal(expected, RulesFileCodec.Decode(encoded).Rules);
    }

    [Fact]
    public void Decode_遇到更高版本_不解释新格式并返回不支持状态()
    {
        var result = RulesFileCodec.Decode("""{"rules":{"futureSchema":true},"version":2}""");
        Assert.Equal(RulesFileStatus.UnsupportedVersion, result.Status);
        Assert.Equal(2, result.Version);
        Assert.Empty(result.Rules);
    }

    [Fact]
    public void Decode_损坏的Json_返回坏文件状态与空列表()
    {
        var result = RulesFileCodec.Decode("{\"rules\":[");
        Assert.Equal(RulesFileStatus.InvalidJson, result.Status);
        Assert.Empty(result.Rules);
    }

    [Fact]
    public void Decode_进程值大小写和空白不同_匹配语义不变()
    {
        var result = RulesFileCodec.Decode(WithRules(Entry("chrome-rule", " Chrome ")));
        var rule = Assert.Single(result.Rules);
        Assert.Equal("Chrome", rule.Value); // 存储去空白，不强制改写用户的大小写。
        var actual = new AppClassifier(result.Rules).Classify("chrome", null);
        Assert.Equal(ClassificationSource.UserProcess, actual.Source);
        Assert.Equal("chrome-rule", actual.RuleId);
    }

    [Fact]
    public void Decode_进程规则带浏览器限定_清除限定()
    {
        var result = RulesFileCodec.Decode(WithRules("""{"value":"code","target":"Process","browserOnly":true}"""));
        var rule = Assert.Single(result.Rules);
        Assert.False(rule.BrowserOnly);
        Assert.True(rule.Enabled);
        Assert.False(string.IsNullOrWhiteSpace(rule.Id));
    }

    [Fact]
    public void Decode_超过一百条_只保留前一百条且顺序不变()
    {
        var entries = Enumerable.Range(1, 101).Select(i => Entry($"id-{i}", "code")).ToArray();
        var result = RulesFileCodec.Decode(WithRules(entries));
        Assert.Equal(RulesFileStatus.Success, result.Status);
        Assert.Equal(Enumerable.Range(1, 100).Select(i => $"id-{i}"), result.Rules.Select(r => r.Id));
        Assert.Equal(1, result.DroppedCount);
    }
}
