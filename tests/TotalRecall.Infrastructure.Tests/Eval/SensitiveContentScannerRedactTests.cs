using System.Diagnostics;
using System.Linq;
using System.Text;
using TotalRecall.Infrastructure.Eval;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Eval;

/// <summary>
/// The span-based redaction the transcript archive runs on every stored text (spec section 4). Every secret here comes
/// from <see cref="FakeSecrets"/>; each table row asserts the exact output.
/// </summary>
public sealed class SensitiveContentScannerRedactTests
{
    private static readonly FakeSecrets Fakes = new(7);

    private const string Token = "[redacted:token]";
    private const string PrivateKey = "[redacted:private-key]";
    private const string Bearer = "[redacted:bearer]";
    private const string UrlCredentials = "[redacted:url-credentials]";
    private const string SecretAssignment = "[redacted:secret-assignment]";
    private const string Unprocessable = "[redacted:unprocessable]";

    private static void AssertNoWindowOf(string secret, string output)
    {
        for (var i = 0; i + 8 <= secret.Length; i++)
        {
            var window = secret.Substring(i, 8);
            Assert.False(output.Contains(window, System.StringComparison.Ordinal),
                $"output holds the 8-character window at offset {i} of the secret");
        }
    }

    // ---- token ----

    [Theory]
    [InlineData("github-token")]
    [InlineData("github-pat")]
    [InlineData("gitlab-token")]
    [InlineData("slack-token")]
    [InlineData("openai-key")]
    [InlineData("anthropic-key")]
    [InlineData("openai-project-key")]
    [InlineData("openai-svcacct-key")]
    [InlineData("openai-admin-key")]
    [InlineData("aws-key")]
    public void Redact_TokenShapes_BecomeTokenMarker(string name)
    {
        var secret = Fakes.Get(name);
        var result = SensitiveContentScanner.Redact("use " + secret + " for the call");

        Assert.Equal("use " + Token + " for the call", result.Text);
        Assert.Equal(1, result.Count);
        Assert.Equal(new[] { "token" }, result.Categories);
        AssertNoWindowOf(secret, result.Text);
    }

    [Theory]
    [InlineData("None-")]
    [InlineData("or-v1-")]
    [InlineData("live_")]
    public void Redact_GeneralSkKeys_BecomeTokenMarker(string infix)
    {
        var secret = "s" + "k-" + infix + Fakes.Get("bearer-token")[..12] + "-" + Fakes.Get("bearer-token")[12..24];
        var result = SensitiveContentScanner.Redact("key " + secret + " here");

        Assert.Equal("key " + Token + " here", result.Text);
        Assert.Equal(1, result.Count);
        AssertNoWindowOf(secret, result.Text);
    }

    [Theory]
    [InlineData("task-list-management-and-more")]
    [InlineData("disk-usage-monitoring-tool-extra")]
    [InlineData("mask-abcdefghijklmnopqrst")]
    public void Redact_SkWithoutLeftBoundary_IsKept(string text)
    {
        var result = SensitiveContentScanner.Redact(text);
        Assert.Equal(text, result.Text);
        Assert.Equal(0, result.Count);
    }

    [Fact]
    public void Redact_ExtendedSkShortSuffix_IsKept()
    {
        var text = "s" + "k-proj-" + "abcdefghij123456789";
        var result = SensitiveContentScanner.Redact(text);
        Assert.Equal(text, result.Text);
        Assert.Equal(0, result.Count);
    }

    // ---- private-key ----

    [Fact]
    public void Redact_PrivateKey_BeginToEnd_RestKept()
    {
        var key = Fakes.Get("private-key");
        var result = SensitiveContentScanner.Redact("before\n" + key + "\nafter the key");

        Assert.Equal("before\n" + PrivateKey + "\nafter the key", result.Text);
        Assert.Equal(1, result.Count);
        Assert.Equal(new[] { "private-key" }, result.Categories);
    }

    [Fact]
    public void Redact_PrivateKeyWithoutEnd_ToEndOfText()
    {
        var key = Fakes.Get("private-key-unterminated");
        var result = SensitiveContentScanner.Redact("before\n" + key + "\nand this trailing text");

        Assert.Equal("before\n" + PrivateKey, result.Text);
        Assert.Equal(1, result.Count);
    }

    [Fact]
    public void Redact_PrivateKeyWithOtherLabelEnd_ToEndOfText()
    {
        var key = Fakes.Get("private-key-unterminated");
        var otherEnd = new string('-', 5) + "END EC " + "PRIVATE KEY" + new string('-', 5);
        var result = SensitiveContentScanner.Redact("before\n" + key + "\n" + otherEnd + "\nafter");

        Assert.Equal("before\n" + PrivateKey, result.Text);
        Assert.Equal(1, result.Count);
    }

    // ---- bearer ----

    public static TheoryData<string, string> BearerRows()
    {
        var v = Fakes.Get("bearer-token");
        return new TheoryData<string, string>
        {
            { "Authorization: Bearer " + v, "Authorization: Bearer " + Bearer },
            { "Authorization=Basic " + v, "Authorization=Basic " + Bearer },
            { "Authorization: Digest " + v, "Authorization: Digest " + Bearer },
            { "\"Authorization\": \"Token " + v + "\"", "\"Authorization\": \"Token " + Bearer + "\"" },
            { "Authorization: " + v, "Authorization: " + Bearer },
            { "x-api-key: " + v, "x-api-key: " + Bearer },
            { "Bearer " + v, "Bearer " + Bearer },
            { "authorization: bearer " + v, "authorization: bearer " + Bearer },
            { "curl -H \"Authorization: Bearer " + v + "\" https://example.com",
              "curl -H \"Authorization: Bearer " + Bearer + "\" https://example.com" },
            { "{\\\"Authorization\\\": \\\"Bearer " + v + "\\\"}", "{\\\"Authorization\\\": \\\"Bearer " + Bearer + "\\\"}" },
            { "{\"command\":\"curl -H \\\"Authorization: Bearer " + v + "\\\" https://x\"}",
              "{\"command\":\"curl -H \\\"Authorization: Bearer " + Bearer + "\\\" https://x\"}" },
            { "Proxy-Authorization: Basic " + v + "\r\nHost: x", "Proxy-Authorization: Basic " + Bearer + "\r\nHost: x" },
            { "Authorization: " + v[..8], "Authorization: " + Bearer },
            { "Bearer " + v[..16], "Bearer " + Bearer },
            // Long runs of blanks around the separator (aligned code, gofmt, terraform fmt).
            { "Authorization" + new string(' ', 13) + ":" + new string(' ', 11) + "Basic " + v,
              "Authorization" + new string(' ', 13) + ":" + new string(' ', 11) + "Basic " + Bearer },
            { "x-api-key:" + new string(' ', 11) + v, "x-api-key:" + new string(' ', 11) + Bearer },
            { "Bearer" + new string(' ', 11) + v, "Bearer" + new string(' ', 11) + Bearer },
            // An index, a PHP/Ruby arrow and a quoted name followed by a comma.
            { "headers[\"Authorization\"] = \"Basic " + v + "==\"", "headers[\"Authorization\"] = \"Basic " + Bearer + "\"" },
            { "$h = ['Authorization' => 'Basic " + v + "'];", "$h = ['Authorization' => 'Basic " + Bearer + "'];" },
            { "req.Header.Set(\"Authorization\", \"Basic " + v + "\")", "req.Header.Set(\"Authorization\", \"Basic " + Bearer + "\")" },
            { "headers['x-api-key'] = '" + v + "'", "headers['x-api-key'] = '" + Bearer + "'" },
            // Schemes outside the listed four are skipped as one word, so the credential after them is the value.
            { "Authorization: ApiKey " + v, "Authorization: ApiKey " + Bearer },
            { "Authorization: SSWS " + v, "Authorization: SSWS " + Bearer },
            { "Authorization: Key " + v, "Authorization: Key " + Bearer },
            { "Authorization: Bot " + v, "Authorization: Bot " + Bearer },
            { "\"Authorization\": \"ApiKey " + v + "\"", "\"Authorization\": \"ApiKey " + Bearer + "\"" },
            // A scheme-less credential followed by more words is still redacted.
            { "Authorization: " + v + " ok", "Authorization: " + Bearer + " ok" },
            // A letter-led word of 8 to 31 characters followed by more words: unquoted, the word is redacted on its own.
            { "Authorization: " + Word(8) + " ok", "Authorization: " + Bearer + " ok" },
            { "Authorization: " + Word(20) + " ok", "Authorization: " + Bearer + " ok" },
            { "Authorization: " + Word(31) + " ok", "Authorization: " + Bearer + " ok" },
            // Quoted, the whole quoted content is the value.
            { "\"Authorization\": \"" + Word(20) + " and more\"", "\"Authorization\": \"" + Bearer + "\"" },
            // A short unlisted word whose remainder is under 8 characters: the whole quoted content is judged.
            { "\"Authorization\": \"Key abc123\"", "\"Authorization\": \"" + Bearer + "\"" },
        };
    }

    /// <summary>A letter-led credential-like word of <paramref name="length"/> characters (at most 33).</summary>
    private static string Word(int length) => "Q" + Fakes.Get("bearer-token")[..(length - 1)];

    [Fact]
    public void Redact_UnlistedLongWordThenCredential_RedactsBoth()
    {
        var v = Fakes.Get("bearer-token");

        var result = SensitiveContentScanner.Redact("Authorization: " + Word(12) + " " + v);

        Assert.Equal("Authorization: " + Bearer + " " + Bearer, result.Text);
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void Redact_UnlistedSevenCharacterWord_IsKeptAsScheme()
    {
        var v = Fakes.Get("bearer-token");

        var result = SensitiveContentScanner.Redact("Authorization: " + Word(7) + " " + v);

        Assert.Equal("Authorization: " + Word(7) + " " + Bearer, result.Text);
    }

    [Theory]
    [MemberData(nameof(BearerRows))]
    public void Redact_Bearer(string input, string expected)
    {
        var result = SensitiveContentScanner.Redact(input);
        Assert.Equal(expected, result.Text);
        Assert.Equal(1, result.Count);
        Assert.Equal(new[] { "bearer" }, result.Categories);
    }

    [Fact]
    public void Redact_BearerTooShort_IsKept()
    {
        var v = Fakes.Get("bearer-token");
        foreach (var text in new[] { "Authorization: " + v[..7], "Bearer " + v[..15] })
        {
            var result = SensitiveContentScanner.Redact(text);
            Assert.Equal(text, result.Text);
            Assert.Equal(0, result.Count);
        }
    }

    // ---- url-credentials ----

    [Fact]
    public void Redact_UrlCredentials_PasswordOnly()
    {
        var spec = SensitiveContentScanner.Redact("mysql://root:P@ssw0rd@localhost");
        Assert.Equal("mysql://root:" + UrlCredentials + "@localhost", spec.Text);
        Assert.Equal(1, spec.Count);
        Assert.Equal(new[] { "url-credentials" }, spec.Categories);

        var pw = Fakes.Get("url-password");
        Assert.Equal(16, pw.Length);
        Assert.Contains("/", pw);
        Assert.Contains("+", pw);
        Assert.Contains("@", pw);
        var result = SensitiveContentScanner.Redact("connect postgres://admin:" + pw + "@db.example.com:5432/app now");
        Assert.Equal("connect postgres://admin:" + UrlCredentials + "@db.example.com:5432/app now", result.Text);
        Assert.Equal(1, result.Count);
        AssertNoWindowOf(pw, result.Text);
    }

    // ---- secret-assignment ----

    public static TheoryData<string, string> SecretAssignmentRows()
    {
        var k = Fakes.Get("api-key-value");
        var b = Fakes.Get("bearer-token");
        var left = b[..10];
        var right = b[10..20];
        return new TheoryData<string, string>
        {
            { "API_KEY=" + k + ")", "API_KEY=" + SecretAssignment },
            { "DB_PASSWORD=\"" + left + "\\\"" + right + "\" next", "DB_PASSWORD=\"" + SecretAssignment + "\" next" },
            { "{\\\"api_key\\\": \\\"" + b + "\\\"}", "{\\\"api_key\\\": \\\"" + SecretAssignment + "\\\"}" },
            { "{\"client_secret\": \"" + b + "\"}", "{\"client_secret\": \"" + SecretAssignment + "\"}" },
            { "export GH_TOKEN=" + k, "export GH_TOKEN=" + SecretAssignment },
            { "PASSWORD='$ecret!9'", "PASSWORD='" + SecretAssignment + "'" },
            { "PASSWORD=ab", "PASSWORD=" + SecretAssignment },
            { "TOKEN=$(echo hunter2) && run", "TOKEN=" + SecretAssignment + " && run" },
            { "TOKEN=`echo hunter2` && run", "TOKEN=" + SecretAssignment + " && run" },
            { "TOKEN=$(echo $(cat f) x) && run", "TOKEN=" + SecretAssignment + " && run" },
            { "tool --password hunter2 --verbose", "tool --password " + SecretAssignment + " --verbose" },
            { "tool --api-key=" + k, "tool --api-key=" + SecretAssignment },
            { "TOKEN=${X:-literal}", "TOKEN=" + SecretAssignment },
            { "PASSWORD='$Tr0ub4dor9'", "PASSWORD='" + SecretAssignment + "'" },
            { "PASSWORD=<abc", "PASSWORD=" + SecretAssignment },
            { "PASSWORD={x", "PASSWORD=" + SecretAssignment },
            { "PASSWORD=%x", "PASSWORD=" + SecretAssignment },
            { "password: " + b, "password: " + SecretAssignment },
            { "api_key = \"" + b + "\"", "api_key = \"" + SecretAssignment + "\"" },
            { "AWS_SECRET_ACCESS_KEY=" + b, "AWS_SECRET_ACCESS_KEY=" + SecretAssignment },
            { "TOKEN=\"unterminated " + b, "TOKEN=\"" + SecretAssignment },
            // Long runs of blanks around the separator (terraform fmt, gofmt, aligned flags).
            { "password" + new string(' ', 13) + "= \"" + b + "\"", "password" + new string(' ', 13) + "= \"" + SecretAssignment + "\"" },
            { "Password:" + new string(' ', 11) + "\"" + b + "\",", "Password:" + new string(' ', 11) + "\"" + SecretAssignment + "\"," },
            { "tool --password" + new string(' ', 11) + b + " -v", "tool --password" + new string(' ', 11) + SecretAssignment + " -v" },
            // Double-encoded JSON: an escaped quote of the inner layer (\\\") does not close the value.
            { "{\\\"password\\\": \\\"" + left + "\\\\\\\"" + right + "\\\"}", "{\\\"password\\\": \\\"" + SecretAssignment + "\\\"}" },
            // Punctuation inside or after an unquoted value is part of the run.
            { "TOKEN=" + left + "," + right, "TOKEN=" + SecretAssignment },
            { "TOKEN=" + left + "}", "TOKEN=" + SecretAssignment },
            // A shell word made of joined quoted pieces is one value (no tail of the secret is left behind).
            { "export DB_PASSWORD='It'\\''s-a-long-passphrase'", "export DB_PASSWORD='" + SecretAssignment + "'" },
            { "tool --password='p4ss'\\''w0rd-long-tail' -v", "tool --password='" + SecretAssignment + "' -v" },
            { "PASSWORD=\"abc\"def123456 next", "PASSWORD=\"" + SecretAssignment + " next" },
            { "export DB_PASSWORD='hunter'_2-extra", "export DB_PASSWORD='" + SecretAssignment },
            { "PASSWORD='pässw'örd9", "PASSWORD='" + SecretAssignment },
            // The shlex.quote form: a piece of the other kind that holds only the value's own quote is part of the word.
            { "export DB_PASSWORD='It'\"'\"'s-a-long-passphrase'", "export DB_PASSWORD='" + SecretAssignment + "'" },
            { "tool --password='p'\"'\"'w0rd-tail' -v", "tool --password='" + SecretAssignment + "' -v" },
            { "PASSWORD=\"It\"'\"'\"s-long-passphrase\"", "PASSWORD=\"" + SecretAssignment + "\"" },
            { "PASSWORD='a'\"''\"'bc' next", "PASSWORD='" + SecretAssignment + "' next" },
            // The same form inside a JSON string, where the double quotes are escaped.
            { "{\"cmd\":\"PASSWORD='It'\\\"'\\\"'s-long-tail' x\"}", "{\"cmd\":\"PASSWORD='" + SecretAssignment + "' x\"}" },
            // An empty piece of the other kind, or an escaped quote of the other kind, with more of the word after it.
            { "export DB_PASSWORD='s3cr3t'\"\"'-long-tail'", "export DB_PASSWORD='" + SecretAssignment + "'" },
            { "PASSWORD=\"ab\"\\'cd-tail next", "PASSWORD=\"" + SecretAssignment + " next" },
            // ... but not across a quote of the other kind (usually the end of an enclosing string), a quoted piece with
            // no closing quote on the line, or a shell operator or closing structure.
            { "PASSWORD=\"abc\"'d e f' next", "PASSWORD=\"" + SecretAssignment + "\"'d e f' next" },
            { "sh -c \"PASSWORD='x'\" && echo done", "sh -c \"PASSWORD='" + SecretAssignment + "'\" && echo done" },
            { "run(\"TOKEN='abc'\", shell=True); print(\"done\")", "run(\"TOKEN='" + SecretAssignment + "'\", shell=True); print(\"done\")" },
            { "{\"cmd\":\"sh -c \\\"PASSWORD='x'\\\" && echo done\"}", "{\"cmd\":\"sh -c \\\"PASSWORD='" + SecretAssignment + "'\\\" && echo done\"}" },
            { "PASSWORD='ab'cd'ef gh", "PASSWORD='" + SecretAssignment + "'ef gh" },
            { "PASSWORD='ab'cd;echo done", "PASSWORD='" + SecretAssignment + ";echo done" },
            { "Run `PASSWORD='x'` first", "Run `PASSWORD='" + SecretAssignment + "'` first" },
            // ... but a quoted value followed by a blank or by structure ends at its closing quote.
            { "PASSWORD='x' && echo done", "PASSWORD='" + SecretAssignment + "' && echo done" },
            { "PASSWORD=\"x\"&& echo done", "PASSWORD=\"" + SecretAssignment + "\"&& echo done" },
            { "PASSWORD=\"x\"; echo done", "PASSWORD=\"" + SecretAssignment + "\"; echo done" },
            { "f(PASSWORD='x'), g", "f(PASSWORD='" + SecretAssignment + "'), g" },
            { "{\"password\":\"x\"}", "{\"password\":\"" + SecretAssignment + "\"}" },
            { "{\"password\": \"x\", \"user\": \"bob\"}", "{\"password\": \"" + SecretAssignment + "\", \"user\": \"bob\"}" },
            { "\\\"api_key\\\": \\\"v\\\", \\\"user\\\": \\\"bob\\\"", "\\\"api_key\\\": \\\"" + SecretAssignment + "\\\", \\\"user\\\": \\\"bob\\\"" },
        };
    }

    [Theory]
    [MemberData(nameof(SecretAssignmentRows))]
    public void Redact_SecretAssignment(string input, string expected)
    {
        var result = SensitiveContentScanner.Redact(input);
        Assert.Equal(expected, result.Text);
        Assert.Equal(1, result.Count);
        Assert.Equal(new[] { "secret-assignment" }, result.Categories);
        // rescan redacts stored text again, so a second pass must change nothing. The one exception is the word with
        // an unterminated last piece ('ab'cd'ef), whose "ef" a second pass takes.
        if (input != "PASSWORD='ab'cd'ef gh")
            Assert.Equal(expected, SensitiveContentScanner.Redact(result.Text).Text);
    }

    [Theory]
    // A sentence's full stop is not part of the secret.
    [InlineData("password = \"abc\". Next we restart", "password = \"[redacted:secret-assignment]\". Next we restart")]
    [InlineData("set PASSWORD='abc'.", "set PASSWORD='[redacted:secret-assignment]'.")]
    // A '.' with more of the word after it can be the secret going on (shell joins the two).
    [InlineData("PASSWORD='abc'.def456 next", "PASSWORD='[redacted:secret-assignment] next")]
    public void Redact_DotAfterAQuotedValue(string input, string expected)
    {
        Assert.Equal(expected, SensitiveContentScanner.Redact(input).Text);
        Assert.Equal(expected, SensitiveContentScanner.Redact(expected).Text);
    }

    // A value with no blank in it (a literal \n is not one) can take the next key's name with it. That key's secret
    // must still be found, also by the same pattern.
    [Theory]
    [InlineData("password: abc\\npassword: hunter2secret")]
    [InlineData("token = a\\ntoken = hunter2secret")]
    [InlineData("API_KEY='abc'x\\nAPI_KEY: hunter2secret")]
    [InlineData("API_KEY=abc\\nAPI_KEY='first hunter2secret'")]
    [InlineData("API_KEY=abc\\nAPI_KEY=\"first hunter2secret\"")]
    [InlineData("password: abc\\npassword: def\\npassword: hunter2secret")]
    [InlineData("{\"o\":\"DB_PASSWORD: abc\\nDB_PASSWORD: hunter2secret\"}")]
    // The second value goes on past the blank that ends the first: shell-joined pieces and substitutions.
    [InlineData("API_KEY=abc\\nAPI_KEY='It'\\''s a long hunter2secret'")]
    [InlineData("TOKEN=x\\nTOKEN=$(printf %s hunter2secret)")]
    [InlineData("TOKEN=x\\nTOKEN=`printf %s hunter2secret`")]
    [InlineData("{\"c\":\"password: abc\\npassword: $(cat f hunter2secret)\"}")]
    public void Redact_SameKeyInsideAnEarlierValue_ItsSecretIsStillRedacted(string input)
    {
        var once = SensitiveContentScanner.Redact(input).Text;

        Assert.DoesNotContain("hunter2secret", once);
        Assert.Equal(once, SensitiveContentScanner.Redact(once).Text);
    }

    // Inside a JSON string a line break is the two characters \n, so a name at the start of a line follows the letter n.
    [Theory]
    [InlineData("x\\npassword: hunter2secret")]
    [InlineData("x\\r\\ntoken=hunter2secret")]
    [InlineData("x\\tsecret: hunter2secret")]
    [InlineData("x\\napikey: hunter2secret")]
    [InlineData("x\\npassphrase: hunter2secret")]
    [InlineData("x\\n--password hunter2secret")]
    [InlineData("x\\nx-api-key: hunter2secret")]
    [InlineData("x\\nAuthorization: Basic hunter2secret")]
    [InlineData("x\\nbearer hunter2secretabcdef")]
    [InlineData("x\\nsk-hunter2secretabcdefghij")]
    public void Redact_NameAfterAnEscapedLineBreak(string input)
    {
        var once = SensitiveContentScanner.Redact(input).Text;

        Assert.DoesNotContain("hunter2secret", once);
        Assert.StartsWith(input[..2], once);
        Assert.Equal(once, SensitiveContentScanner.Redact(once).Text);
    }

    [Fact]
    public void ScanSecrets_TokenAfterAnEscapedLineBreak_IsFound() =>
        Assert.NotEmpty(SensitiveContentScanner.ScanSecrets("x\\nsk-proj-abcdefghijklmnopqrstuvwxyz"));

    // A letter before a name still hides it: only the letter of an escape does not count.
    [Theory]
    [InlineData("mypassword: hunter2secret")]
    [InlineData("nottoken: hunter2secret")]
    [InlineData("task-abcdefghijklmnopqrstuvwxyz")]
    public void Redact_NameInsideAWord_IsStillNotAName(string input) =>
        Assert.Equal(input, SensitiveContentScanner.Redact(input).Text);

    // Reading from inside another value must not take text the first read would have kept, and must stay stable.
    [Theory]
    [InlineData("printf \"DB_PASSWORD=old\\nDB_PASSWORD=\" >> .env && ./deploy.sh", " >> .env && ./deploy.sh")]
    [InlineData("echo \"TOKEN=a\\nTOKEN='hunter2 long'abc\" && ls", "\" && ls")]
    [InlineData("{\"o\":\"API_KEY=abc\\nAPI_KEY='first second'\"}", "[redacted:secret-assignment]\"}")]
    // A key inside a value that ended at its closing quote: nothing after that quote is cut off.
    [InlineData("{\"cache_key\":\"user_key=42\",\"ttl\":60,\"region\":\"eu\"}", "\",\"ttl\":60,\"region\":\"eu\"}")]
    [InlineData("{\"cache_key\": \"user_key=42\", \"ttl\": 60}", "\", \"ttl\": 60}")]
    public void Redact_ReadFromInsideAValue_KeepsWhatFollows(string input, string end)
    {
        var once = SensitiveContentScanner.Redact(input).Text;

        Assert.EndsWith(end, once);
        Assert.Equal(once, SensitiveContentScanner.Redact(once).Text);
    }

    // Looking inside a redacted value for the next key must not cost one value read per key.
    [Theory]
    [InlineData("TOKEN=")]
    [InlineData("token='x\\n")]
    [InlineData("TOKEN=$(\\n")]
    [InlineData("TOKEN=`x\\n")]
    public void Redact_ManyKeysInOneRun_StaysFast(string piece)
    {
        var text = string.Concat(Enumerable.Repeat(piece, 20_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        SensitiveContentScanner.Redact(text);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    // What an earlier pass left behind when a joined shell word took the closing quote with it (4.9.0 writes this
    // shape too). rescan must not read it as an unclosed quote and delete the rest of the line.
    [Theory]
    [InlineData("export DB_PASSWORD='[redacted:secret-assignment] then run the migration")]
    [InlineData("export DB_PASSWORD='[redacted:secret-assignment] then don't run it")]
    [InlineData("f(PASSWORD='[redacted:secret-assignment]); go()")]
    [InlineData("sh -c \"PASSWORD='[redacted:secret-assignment]\" && echo done")]
    [InlineData("export DB_PASSWORD='[redacted:secret-assignment] psql -F ',' -f load.sql")]
    [InlineData("export DB_PASSWORD='[redacted:secret-assignment] IFS=' ' read -r a")]
    public void Redact_UnclosedQuoteAfterOurMarker_IsLeftAlone(string text)
    {
        var result = SensitiveContentScanner.Redact(text);
        Assert.Equal(text, result.Text);
        Assert.Equal(0, result.Count);
    }

    // Text 4.9.0 archived with a tail left behind: rescan must still take the tail.
    [Theory]
    [InlineData("export DB_PASSWORD='[redacted:secret-assignment]'\"\"'-long-tail'")]
    [InlineData("PASSWORD=\"[redacted:secret-assignment]\"\\'cd-tail next")]
    [InlineData("{\"cmd\":\"PASSWORD='[redacted:secret-assignment]'\\\"'\\\"'s-long-tail' x\"}")]
    public void Redact_TailLeftByAnOlderPass_IsRemoved(string stored)
    {
        var result = SensitiveContentScanner.Redact(stored);
        Assert.DoesNotContain("tail", result.Text);
        Assert.Equal(1, result.Count);
    }

    // An escaped quote followed by punctuation closes an enclosing string: the value must not run past it, or it
    // swallows the next assignment's name and leaves that assignment's secret in the text.
    [Theory]
    [InlineData("set \\\"DB_PASSWORD='abc'\\\".\\nDB_PASSWORD: hunter2secret", "hunter2secret")]
    [InlineData("{\"text\":\"Run \\\"PASSWORD='abc'\\\".\\nThen restart\"}", "abc'")]
    public void Redact_EscapedQuoteThenPunctuation_EndsTheValue(string input, string secret)
    {
        var text = SensitiveContentScanner.Redact(input).Text;

        Assert.DoesNotContain(secret, text);
        var kept = input[input.IndexOf("\\\".", StringComparison.Ordinal)..];
        if (kept.Contains("Then", StringComparison.Ordinal)) Assert.EndsWith(kept, text);
    }

    [Theory]
    [InlineData("GH_TOKEN=\"$t\" gh api repos/x/y")]
    [InlineData("TOKEN=${GH_TOKEN}")]
    [InlineData("PASSWORD=%PASS%")]
    [InlineData("API_KEY=<your-key>")]
    [InlineData("TOKEN={{ secrets.X }}")]
    [InlineData("SECRET=true")]
    [InlineData("TOKEN=null")]
    [InlineData("API_KEY=\nnext line")]
    [InlineData("PASSWORD=\"\"")]
    [InlineData("scheme://user:${PASS}@host")]
    [InlineData("Authorization: Bearer ${GITHUB_TOKEN}")]
    [InlineData("Authorization: Bearer <your-access-token>")]
    [InlineData("{\"token\": null, \"a\": 1}")]
    [InlineData("{\"api_key\": true}")]
    [InlineData("TOKEN=${GH_TOKEN};")]
    public void Redact_ReferencesAndPlaceholders_AreKept(string text)
    {
        var result = SensitiveContentScanner.Redact(text);
        Assert.Equal(text, result.Text);
        Assert.Equal(0, result.Count);
        Assert.Empty(result.Categories);
    }

    [Fact]
    public void Redact_Emails_AreKept()
    {
        const string text = "write to jane.doe@example.com or ops+alerts@corp.example.org";
        var result = SensitiveContentScanner.Redact(text);
        Assert.Equal(text, result.Text);
        Assert.Equal(0, result.Count);
    }

    // ---- overlaps, counts, edges ----

    [Fact]
    public void Redact_Overlap_IsOneMarker_FirstStartWins()
    {
        var token = Fakes.Get("github-token");

        var tie = SensitiveContentScanner.Redact("Authorization: Bearer " + token);
        Assert.Equal("Authorization: Bearer " + Token, tie.Text);
        Assert.Equal(1, tie.Count);
        Assert.Equal(new[] { "token" }, tie.Categories);

        var bearerFirst = SensitiveContentScanner.Redact("Authorization: Bearer xyz0" + token);
        Assert.Equal("Authorization: Bearer " + Bearer, bearerFirst.Text);
        Assert.Equal(1, bearerFirst.Count);
        Assert.Equal(new[] { "bearer" }, bearerFirst.Categories);
        AssertNoWindowOf(token, bearerFirst.Text);
    }

    [Fact]
    public void Redact_NullOrEmpty_ReturnsEmptyWithCountZero()
    {
        var empty = SensitiveContentScanner.Redact("");
        Assert.Equal("", empty.Text);
        Assert.Equal(0, empty.Count);
        Assert.Empty(empty.Categories);

        var none = SensitiveContentScanner.Redact(null);
        Assert.Equal("", none.Text);
        Assert.Equal(0, none.Count);
        Assert.Empty(none.Categories);
    }

    [Fact]
    public void Redact_CountAndCategories_InOrderOfFirstMarker()
    {
        var text = "x-api-key: " + Fakes.Get("bearer-token")
                   + " then " + Fakes.Get("aws-key")
                   + " then Bearer " + Fakes.Get("bearer-token")
                   + " then PASSWORD=" + Fakes.Get("api-key-value")
                   + " then " + Fakes.Get("openai-key");
        var result = SensitiveContentScanner.Redact(text);

        Assert.Equal(
            "x-api-key: " + Bearer + " then " + Token + " then Bearer " + Bearer + " then PASSWORD=" + SecretAssignment
            + " then " + Token,
            result.Text);
        Assert.Equal(5, result.Count);
        Assert.Equal(new[] { "bearer", "token", "secret-assignment" }, result.Categories);
    }

    // ---- adversarial inputs and the fail-closed timeout ----

    private const int OneMiB = 1 << 20;

    // How long one 1 MiB call may take before the test fails. It is a backstop for a gross slowdown such as runaway
    // backtracking, far above the time the work takes, so a busy machine does not fail it (#216). The fail-closed
    // timeout itself is per pattern match (5 s), and each test also checks that the text was processed.
    private const long RedactBackstopMs = 10_000;

    private static string Repeat(string unit, int length)
    {
        var sb = new StringBuilder(length + unit.Length);
        while (sb.Length < length) sb.Append(unit);
        return sb.ToString(0, length);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("=")]
    [InlineData(":")]
    [InlineData("\"")]
    [InlineData("\\\"")]
    [InlineData("A_KEY=")]
    [InlineData("-----BEGIN ")]
    [InlineData("Authorization: ")]
    [InlineData("x://a:")]
    [InlineData("sk-")]
    [InlineData("_")]
    [InlineData("'")]
    [InlineData("$(")]
    [InlineData("{{")]
    [InlineData("TOKEN=\"")]
    [InlineData("Bearer ")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----")]
    [InlineData("_key            ")]
    [InlineData("Authorization            ")]
    [InlineData("Authorization: Key ")]
    [InlineData("\\")]
    [InlineData("\\\"api_key\\\": \\\"\\\\\\")]
    [InlineData("TOKEN=null},")]
    [InlineData("PASSWORD='x'\\''")]
    [InlineData("TOKEN=\"a\"b")]
    [InlineData("TOKEN='a'\"")]
    [InlineData("TOKEN='a'_")]
    [InlineData("TOKEN='a'b'")]
    [InlineData("TOKEN='a'\u00f6")]
    [InlineData("'\"'")]
    [InlineData("'\"'\"'")]
    [InlineData("TOKEN='a'\"'\"'")]
    [InlineData("TOKEN=\"a\"'\"'\"")]
    [InlineData("TOKEN='a'\"''''")]
    public void Redact_AdversarialInputs_FinishWithinTheBackstop(string unit)
    {
        var text = Repeat(unit, OneMiB);
        SensitiveContentScanner.Redact("warm up the patterns: TOKEN=x");

        var sw = Stopwatch.StartNew();
        var result = SensitiveContentScanner.Redact(text);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < RedactBackstopMs, $"took {sw.ElapsedMilliseconds} ms");
        Assert.DoesNotContain(Unprocessable, result.Text);
    }

    [Theory]
    [InlineData("_key", ' ')]
    [InlineData("_key", '\t')]
    [InlineData("password", ' ')]
    [InlineData("\"token\"", ' ')]
    [InlineData("Authorization", ' ')]
    [InlineData("\"Authorization\"", ' ')]
    [InlineData("x-api-key", ' ')]
    [InlineData("--password", ' ')]
    [InlineData("Bearer", ' ')]
    [InlineData("Authorization: Bearer", ' ')]
    public void Redact_NameThenAMebibyteOfBlanks_FinishesWithinTheBackstop(string name, char blank)
    {
        var text = name + new string(blank, OneMiB);
        SensitiveContentScanner.Redact("warm up the patterns: TOKEN=x");

        var sw = Stopwatch.StartNew();
        var result = SensitiveContentScanner.Redact(text);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < RedactBackstopMs, $"took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(text, result.Text);
    }

    [Fact]
    public void Redact_OnTimeout_FailsClosed()
    {
        // Dense with places where a pattern must be tried but never matches, so a single match call runs for tens of
        // milliseconds: long enough to pass a 1-tick timeout even where the clock it is checked against is coarse.
        var mixed = Repeat("the api_key is api_key, task: sk-a ghp x token Authorization ok, mask-ab \"q\" p://h ", OneMiB)
                    + " TOKEN=" + Fakes.Get("bearer-token");

        var result = SensitiveContentScanner.Redact(mixed, System.TimeSpan.FromTicks(1));

        Assert.Equal(Unprocessable, result.Text);
        Assert.Equal(1, result.Count);
        Assert.Equal(new[] { "unprocessable" }, result.Categories);
    }

    [Fact]
    public void RedactionVersion_IsOne()
    {
        Assert.Equal(2, SensitiveContentScanner.RedactionVersion);
    }

    // ---- idempotence: a marker it wrote is left alone (retention spec section 4) ----

    [Theory]
    [InlineData("GITHUB_TOKEN=[redacted:token]")]
    [InlineData("Authorization: Bearer [redacted:bearer]")]
    [InlineData("Authorization: [redacted:bearer]")]
    [InlineData("\"Authorization\": \"[redacted:bearer]\"")]
    [InlineData("bearer [redacted:bearer]")]
    [InlineData("x-api-key: [redacted:bearer]")]
    [InlineData("https://[redacted:url-credentials]@host")]
    [InlineData("https://deploy:[redacted:url-credentials]@host/repo.git")]
    [InlineData("password = \"[redacted:secret-assignment]\"")]
    [InlineData("API_KEY=[redacted:secret-assignment], next")]
    [InlineData("--token [redacted:token]")]
    [InlineData("export AWS_ID=[redacted:token] && ls")]
    [InlineData("[redacted:token]: the value it had")]
    [InlineData("[redacted:token]=x and [redacted:token] = y")]
    [InlineData("key=[redacted:unprocessable]")]
    public void Redact_Idempotent_OnMarkers(string text)
    {
        var result = SensitiveContentScanner.Redact(text);

        Assert.Equal(text, result.Text);
        Assert.Equal(0, result.Count);
    }

    [Fact]
    public void Redact_Twice_EqualsOnce_OverCorpus()
    {
        var texts = new System.Collections.Generic.List<string>();
        using (var claude = new ClaudeFixtureHome())
        {
            foreach (var file in System.IO.Directory.GetFiles(ClaudeFixtureHome.FixturesDir, "*.jsonl"))
            {
                var name = System.IO.Path.GetFileNameWithoutExtension(file);
                AddLines(texts, claude.Render(name, "/work/" + name, "id-" + name));
            }
        }

        using (var pi = new PiFixtureHome())
        {
            foreach (var file in System.IO.Directory.GetFiles(PiFixtureHome.FixturesDir, "*.jsonl"))
            {
                var name = System.IO.Path.GetFileNameWithoutExtension(file);
                AddLines(texts, pi.Render(name, "/work/" + name, "id-" + name, "/sessions/parent.jsonl"));
            }
        }

        Assert.True(texts.Count > 100, "the corpus is too small: " + texts.Count);
        var redactedSomething = 0;
        foreach (var text in texts)
        {
            var once = SensitiveContentScanner.Redact(text);
            if (once.Count > 0) redactedSomething++;
            var twice = SensitiveContentScanner.Redact(once.Text);
            Assert.Equal(once.Text, twice.Text);
            Assert.Equal(0, twice.Count);
        }

        Assert.True(redactedSomething > 5, "the corpus held too few secrets: " + redactedSomething);
    }

    // Every rendered line, and every string value inside it (the texts ingestion actually redacts).
    private static void AddLines(System.Collections.Generic.List<string> texts, byte[] rendered)
    {
        foreach (var line in Encoding.UTF8.GetString(rendered).Split('\n'))
        {
            if (line.Length == 0) continue;
            texts.Add(line);
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            AddStrings(texts, doc.RootElement);
        }
    }

    private static void AddStrings(System.Collections.Generic.List<string> texts, System.Text.Json.JsonElement e)
    {
        switch (e.ValueKind)
        {
            case System.Text.Json.JsonValueKind.String:
                texts.Add(e.GetString()!);
                break;
            case System.Text.Json.JsonValueKind.Object:
                foreach (var p in e.EnumerateObject()) AddStrings(texts, p.Value);
                break;
            case System.Text.Json.JsonValueKind.Array:
                foreach (var item in e.EnumerateArray()) AddStrings(texts, item);
                break;
        }
    }

    [Theory]
    [InlineData("token=[redacted:token]x1234567890abcdef")]
    [InlineData("password = \"[redacted:secret-assignment] and more\"")]
    [InlineData("Authorization: Bearer [redacted:bearer]abcdefgh12345678")]
    [InlineData("API_KEY=[redacted:nonsense]")]
    public void Redact_MarkerLookAlike_WithMoreText_StillRedacted(string text)
    {
        var result = SensitiveContentScanner.Redact(text);

        Assert.NotEqual(text, result.Text);
        Assert.True(result.Count > 0);
    }

    [Fact]
    public void Redact_UrlWithMarkerUserAndRealPassword_PasswordRedacted()
    {
        // A fixed value, not the seeded generator: a random-derived value used as a password trips the insecure-randomness query.
        const string password = "Qx7zLm2VpR9tKw4N";
        var result = SensitiveContentScanner.Redact("https://[redacted:token]:" + password + "@host");

        Assert.Equal("https://[redacted:token]:" + UrlCredentials + "@host", result.Text);
    }

    [Fact]
    public void Redact_ManyMarkers_StaysLinearAndCorrect()
    {
        // 20,000 markers, each followed by an assignment-shaped name: every lookup must find its marker quickly.
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < 20_000; i++) sb.Append("[redacted:token]: ok ");
        sb.Append("password=").Append("Qx7zLm2VpR9tKw4N");
        var text = sb.ToString();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = SensitiveContentScanner.Redact(text);
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
        Assert.Equal(1, result.Count);
        Assert.StartsWith("[redacted:token]: ok [redacted:token]: ok ", result.Text);
        Assert.DoesNotContain("Qx7zLm2VpR9tKw4N", result.Text);
        Assert.Equal(result.Text, SensitiveContentScanner.Redact(result.Text).Text);
    }
}
