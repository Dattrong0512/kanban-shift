using KanbanShift.Infrastructure.Redaction;

namespace KanbanShift.Tests;

public class RedactorTests
{
    private readonly SecretRedactor _r = new();

    [Theory]
    [InlineData("key sk-ant-api03-AbCdEfGh123456789")]
    [InlineData("OPENAI sk-proj-abcdefghijklmnopqrstuvwxyz012345")]
    [InlineData("atl ATATT3xFfGF0abcdefghijklmnopqrstuvwxyz")]
    [InlineData("gh ghp_abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("jwt eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abcdefghijklmnop")]
    public void Masks_known_key_formats(string input)
    {
        var output = _r.Redact(input);
        Assert.Contains(SecretRedactor.Mask, output, StringComparison.Ordinal);
        Assert.DoesNotContain(input.Split(' ')[1], output, StringComparison.Ordinal);
    }

    [Fact]
    public void Masks_headers_json_fields_connection_strings_and_private_keys()
    {
        var input = """
            Authorization: Bearer abc.def.ghi
            {"access_token":"tok-123456","refresh_token":"ref-987654","note":"keep"}
            Server=x;Password=hunter22;Database=y
            -----BEGIN RSA PRIVATE KEY-----
            MIIEow...
            -----END RSA PRIVATE KEY-----
            """;
        var output = _r.Redact(input);
        foreach (var leaked in new[] { "abc.def.ghi", "tok-123456", "ref-987654", "hunter22", "MIIEow" })
        {
            Assert.DoesNotContain(leaked, output, StringComparison.Ordinal);
        }

        Assert.Contains("\"note\":\"keep\"", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Masks_registered_runtime_secret_and_ignores_short_values()
    {
        _r.Register("my-very-secret-value");
        _r.Register("short");
        var output = _r.Redact("x my-very-secret-value y short");
        Assert.Equal($"x {SecretRedactor.Mask} y short", output);
    }
}
