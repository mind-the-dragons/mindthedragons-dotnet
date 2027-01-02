using System.Text.Json;
using Xunit;

namespace MindTheDragons.Tests;

public class FiltersTests
{
    [Theory]
    [InlineData("""{"_meta":{"x-codex-turn-metadata":{"model":"gpt-6.3-astra"}}}""", "gpt-6.3-astra")]
    [InlineData("""{"_meta":{"x-codex-turn-metadata":{"model":" "}}}""", "written")]
    [InlineData("""{"_meta":{"x-codex-turn-metadata":{"model":5}}}""", "written")]
    [InlineData("""{"_meta":"text"}""", "written")]
    [InlineData("{}", "written")]
    public void TheModelAnAppNamesOnTheCallGoesFirst(string parameters, string want)
    {
        using var read = JsonDocument.Parse(parameters);
        Assert.Equal(want, Observe.ModelSaid(read.RootElement, "written"));
    }

    [Fact]
    public void ValuesAgainstTheSharedCases()
    {
        var count = 0;
        var wrong = new List<string>();
        foreach (var one in Cases.Read("safe-value-cases.json"))
        {
            count++;
            var got = Filters.SafeValue(one.GetProperty("name").GetString()!, Cases.Joined(one));
            if (got != Cases.Want(one)) wrong.Add($"{one.GetProperty("name")} {Cases.Joined(one)}: got \"{got}\", want \"{Cases.Want(one)}\"");
        }
        Assert.True(count >= 100);
        Assert.Empty(wrong);
    }

    [Fact]
    public void ReasonsAgainstTheSharedCases()
    {
        var count = 0;
        var wrong = new List<string>();
        foreach (var one in Cases.Read("safe-reason-cases.json"))
        {
            count++;
            var got = Filters.SafeReason(Cases.Joined(one));
            if (got != Cases.Want(one)) wrong.Add($"{Cases.Joined(one)}: got \"{got}\", want \"{Cases.Want(one)}\"");
        }
        Assert.True(count >= 30);
        Assert.Empty(wrong);
    }

    [Fact]
    public void ModelNamesAgainstTheSharedCases()
    {
        var count = 0;
        var wrong = new List<string>();
        foreach (var one in Cases.Read("model-name-cases.json"))
        {
            count++;
            var got = Filters.SafeModel(Cases.Joined(one));
            if (got != Cases.Want(one)) wrong.Add($"{Cases.Joined(one)}: got \"{got}\", want \"{Cases.Want(one)}\"");
        }
        Assert.True(count >= 30);
        Assert.Empty(wrong);
    }

    [Fact]
    public void PlainIdsAgainstTheSharedCases()
    {
        var count = 0;
        var wrong = new List<string>();
        foreach (var one in Cases.Read("plain-id-cases.json"))
        {
            count++;
            var got = Filters.PlainId(Cases.Joined(one));
            if (got != (one.GetProperty("want").ValueKind == JsonValueKind.True)) wrong.Add($"{Cases.Joined(one)}: got {got}");
        }
        Assert.True(count >= 30);
        Assert.Empty(wrong);
    }

    [Fact]
    public void AddressesAgainstTheSharedCases()
    {
        var count = 0;
        var wrong = new List<string>();
        foreach (var one in Cases.Read("address-cases.json"))
        {
            count++;
            var got = Filters.PublicAddress(one.GetProperty("seen").GetString());
            if (got != one.GetProperty("sent").GetString()) wrong.Add($"{one.GetProperty("seen")}: got \"{got}\", want {one.GetProperty("sent")}");
        }
        Assert.True(count >= 30);
        Assert.Empty(wrong);
    }

    [Theory]
    [InlineData(1.0, "1")]
    [InlineData(0.5, "0.5")]
    [InlineData(50.5, "50.5")]
    [InlineData(-3.25, "-3.25")]
    [InlineData(1e21, "1e+21")]
    [InlineData(1e-7, "1e-7")]
    [InlineData(0.000001, "0.000001")]
    [InlineData(123456789012345680000.0, "123456789012345680000")]
    [InlineData(100.0, "100")]
    [InlineData(0.0, "0")]
    public void NumbersAreWrittenTheWayJavaScriptWritesThem(double value, string want) => Assert.Equal(want, Json.NumberText(value));
}
