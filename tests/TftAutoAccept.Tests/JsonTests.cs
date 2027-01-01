using System.Collections.Generic;

namespace TftAutoAccept.Tests;

internal sealed class JsonTests
{
    [Test]
    public void ReadsEveryKindOfValue()
    {
        var data = (Dictionary<string, object?>)Json.Parse(
            " {\"a\": [1, -2.5e2, true, false, null], \"b\": {\"c\": \"x\\n\\u00e1\\\\\\\"\"}, \"a b\": \"\"} ")!;
        Assert.Sequence(new object?[] { 1.0, -250.0, true, false, null }, (List<object?>)data["a"]!);
        Assert.Equal("x\ná\\\"", ((Dictionary<string, object?>)data["b"]!)["c"]);
        Assert.Equal("", data["a b"]);
        Assert.Equal(0, ((Dictionary<string, object?>)Json.Parse("{}")!).Count);
        Assert.Equal(0, ((List<object?>)Json.Parse("[ ]")!).Count);
    }

    [Test]
    public void RejectsAnythingThatIsNotStrictJson()
    {
        foreach (string text in new[]
                 {
                     "", " ", "{", "[1,]", "{\"a\":1,}", "{'a':1}", "{a:1}", "NaN", "Infinity", "01", "1.", ".5", "+1",
                     "1e", "1e999", "tru", "nulls", "\"abc", "\"\n\"", "\"\\x\"", "\"\\u12\"", "\"\\u12 4\"", "{} {}",
                     "[1 2]", "{\"a\" 1}", new string('[', 100) + new string(']', 100),
                 })
            Assert.False(Json.TryParse(text, out _), text);
    }
}
