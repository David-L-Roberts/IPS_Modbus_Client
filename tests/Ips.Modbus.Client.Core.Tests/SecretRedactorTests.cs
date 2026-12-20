using Ips.Modbus.Client.Core.Observability;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class SecretRedactorTests
{
    [Fact]
    public void RedactsRegisteredLiteralSecretsLongestFirst()
    {
        var redactor = new SecretRedactor(["pass", "super-secret-password", "bearer-token-xyz", null, ""]);

        var output = redactor.Redact("Connecting with super-secret-password and bearer-token-xyz (hint: pass)");

        Assert.DoesNotContain("super-secret-password", output, StringComparison.Ordinal);
        Assert.DoesNotContain("bearer-token-xyz", output, StringComparison.Ordinal);
        Assert.DoesNotContain("pass", output, StringComparison.Ordinal);
        Assert.Contains("***REDACTED***", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Host=db.local;Port=5432;Username=ips;Password=mySecret!;Database=hist", "mySecret!")]
    [InlineData("host=db.local;pwd=\"quoted;secret\";sslmode=require", "quoted;secret")]
    [InlineData("Host=db.local;Passfile=/etc/pgpass.conf;Database=hist", "/etc/pgpass.conf")]
    [InlineData("Host=db.local;SslPassword=cert-pass-123;Database=hist", "cert-pass-123")]
    [InlineData("postgresql://ips_user:uriSecret99@db.local:5432/hist?sslmode=require", "uriSecret99")]
    [InlineData("cli args: --db-password cliSecretValue --host 10.0.1.20", "cliSecretValue")]
    [InlineData("cli args: --db-password=cliEqSecret --host 10.0.1.20", "cliEqSecret")]
    [InlineData("env OTEL_EXPORTER_OTLP_HEADERS=authorization=Bearer abc123", "Bearer abc123")]
    public void RedactsKnownCredentialPatterns(string input, string secret)
    {
        var redactor = new SecretRedactor();

        var output = redactor.Redact(input);

        Assert.DoesNotContain(secret, output, StringComparison.Ordinal);
        Assert.Contains(SecretRedactor.RedactedPlaceholder, output, StringComparison.Ordinal);
    }

    [Fact]
    public void SanitizeConnectionStringRedactsPasswordKeysAndUriPasswords()
    {
        var redactor = new SecretRedactor();

        var kv = redactor.SanitizeConnectionString("Host=db.local;Port=5432;Database=ips;Username=app;Password=TopSecret1;Passfile=/tmp/pgpass;SslPassword=CertSecret");
        Assert.DoesNotContain("TopSecret1", kv, StringComparison.Ordinal);
        Assert.DoesNotContain("/tmp/pgpass", kv, StringComparison.Ordinal);
        Assert.DoesNotContain("CertSecret", kv, StringComparison.Ordinal);
        Assert.Contains("db.local", kv, StringComparison.Ordinal);
        Assert.Contains("ips", kv, StringComparison.Ordinal);

        var uri = redactor.SanitizeConnectionString("postgres://app:UriSecret@db.local:5432/ips");
        Assert.DoesNotContain("UriSecret", uri, StringComparison.Ordinal);
        Assert.Contains("db.local:5432/ips", uri, StringComparison.Ordinal);
    }

    [Fact]
    public void SanitizeConnectionStringUsesPluggableSanitizerWhenProvided()
    {
        var redactor = new SecretRedactor([], new StubSanitizer());

        var output = redactor.SanitizeConnectionString("Host=db.local;Password=secret");

        Assert.Equal("sanitized:Host=db.local", output);
    }

    [Theory]
    [InlineData("password", true)]
    [InlineData("DB_PASSWORD", true)]
    [InlineData("pwd", true)]
    [InlineData("passfile", true)]
    [InlineData("sslpassword", true)]
    [InlineData("ssl_password", true)]
    [InlineData("pgpassword", true)]
    [InlineData("OTEL_EXPORTER_OTLP_HEADERS", true)]
    [InlineData("authorization", true)]
    [InlineData("api_key", true)]
    [InlineData("token", true)]
    [InlineData("secret", true)]
    [InlineData("target_server", false)]
    [InlineData("unit_id", false)]
    public void IsSensitiveAttributeKeyMatchesExpectedKeys(string key, bool expected) =>
        Assert.Equal(expected, SecretRedactor.IsSensitiveAttributeKey(key));

    [Fact]
    public void RedactExceptionRedactsOuterInnerAndAggregateExceptions()
    {
        var redactor = new SecretRedactor(["runtime-secret"]);
        var inner = new InvalidOperationException("Failed with Password=innerPass and runtime-secret");
        var aggregate = new AggregateException("Aggregated failure with OTEL_EXPORTER_OTLP_HEADERS=x-api-key=tok99", inner);

        var output = redactor.RedactException(aggregate);

        Assert.DoesNotContain("runtime-secret", output, StringComparison.Ordinal);
        Assert.DoesNotContain("innerPass", output, StringComparison.Ordinal);
        Assert.DoesNotContain("tok99", output, StringComparison.Ordinal);
        Assert.Contains(SecretRedactor.RedactedPlaceholder, output, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractCliPasswordSecretsHandlesSeparateAndEqualsForms()
    {
        var secrets = SecretRedactor.ExtractCliPasswordSecrets(
            ["run", "--db-password", "sep-secret", "--db-password=eq-secret", "--host", "10.0.0.1"]);

        Assert.Contains("sep-secret", secrets);
        Assert.Contains("eq-secret", secrets);
        Assert.Equal(2, secrets.Count);
    }

    private sealed class StubSanitizer : IConnectionStringSanitizer
    {
        public string Sanitize(string connectionString) => "sanitized:Host=db.local";
    }
}
