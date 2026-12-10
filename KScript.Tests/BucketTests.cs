using System.Globalization;

using KScript.Runtime;
using KScript.Storage.Buckets;

namespace KScript.Tests;

/// <summary>AWS Signature Version 4, checked against the examples in AWS's own S3 documentation.</summary>
public sealed class S3SignerTests
{
    private const string AwsKey = "AKIAIOSFODNN7EXAMPLE";
    private const string AwsSecret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private static readonly DateTime At = new(2013, 5, 24, 0, 0, 0, DateTimeKind.Utc);
    private const string EmptyHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    [Fact]
    public void A_get_object_request_is_signed_as_aws_documents()
    {
        var headers = new Dictionary<string, string>
        {
            ["host"] = "examplebucket.s3.amazonaws.com",
            ["range"] = "bytes=0-9",
            ["x-amz-content-sha256"] = EmptyHash,
            ["x-amz-date"] = "20130524T000000Z",
        };
        string authorization = S3Signer.Authorization("GET", "/test.txt", null, headers, EmptyHash, "us-east-1", AwsKey, AwsSecret, At);
        Assert.Equal("AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, "
            + "SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41", authorization);
    }

    [Fact]
    public void A_list_request_signs_its_query_sorted()
    {
        var headers = new Dictionary<string, string>
        {
            ["host"] = "examplebucket.s3.amazonaws.com",
            ["x-amz-content-sha256"] = EmptyHash,
            ["x-amz-date"] = "20130524T000000Z",
        };
        var query = new[] { new KeyValuePair<string, string>("prefix", "J"), new KeyValuePair<string, string>("max-keys", "2") };
        string authorization = S3Signer.Authorization("GET", "/", query, headers, EmptyHash, "us-east-1", AwsKey, AwsSecret, At);
        Assert.EndsWith("Signature=34b48302e7b5fa45bde8084f4b7868a86f0a534bc59db6670ed5711ef69dc6f7", authorization);
    }

    [Fact]
    public void A_presigned_url_is_signed_as_aws_documents()
    {
        string query = S3Signer.PresignedQuery("GET", "examplebucket.s3.amazonaws.com", "/test.txt", null, "us-east-1", AwsKey, AwsSecret, null, At, 86400);
        Assert.Contains("X-Amz-Credential=AKIAIOSFODNN7EXAMPLE%2F20130524%2Fus-east-1%2Fs3%2Faws4_request", query);
        Assert.EndsWith("X-Amz-Signature=aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404", query);
    }

    [Theory]
    [InlineData("photos/ann smith.png", true, "photos/ann%20smith.png")]
    [InlineData("a+b=c&d", false, "a%2Bb%3Dc%26d")]
    [InlineData("café/~x_y-z.txt", true, "caf%C3%A9/~x_y-z.txt")]
    public void Names_are_encoded_as_s3_signs_them(string text, bool keepSlash, string expected) =>
        Assert.Equal(expected, S3Signer.Encode(text, keepSlash));
}

/// <summary>@bucket() against <see cref="FakeS3"/>, which checks each request's signature as a real server does.</summary>
public sealed class BucketTests : IDisposable
{
    private readonly FakeS3 server = FakeS3.Shared.Value;
    private readonly string project = Path.Combine(Path.GetTempPath(), "kscript-bucket-" + Guid.NewGuid().ToString("N"));

    public BucketTests()
    {
        server.Reset();
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "kscript.json"), server.Config());
    }

    public void Dispose()
    {
        try { Directory.Delete(project, recursive: true); } catch (IOException) { }
    }

    private string Run(string code) => ScriptRunner.Run("import KScript.Storage\n\n" + code, path: Path.Combine(project, "app.kscript")).TrimEnd('\n');

    private KScriptException Fails(string code) => Assert.Throws<KScriptException>(() => Run(code));

    [Fact]
    public void Text_written_is_read_back()
    {
        Assert.Equal("Buy milk", Run("@bucket()->write('notes/today.txt', 'Buy milk')\necho @bucket()->read('notes/today.txt')"));
        Assert.Equal("Buy milk", server.Text("uploads", "notes/today.txt"));
        Assert.Equal("text/plain", server.TypeOf("uploads", "notes/today.txt"));
    }

    [Fact]
    public void A_map_is_written_as_json_and_read_as_a_map()
    {
        Assert.Equal("dark", Run("@bucket()->write('settings.json', { theme: 'dark' })\necho @bucket()->read('settings.json').theme"));
        Assert.Contains("\"theme\": \"dark\"", server.Text("uploads", "settings.json"));
        Assert.Equal("application/json", server.TypeOf("uploads", "settings.json"));
    }

    [Fact]
    public void Bytes_go_in_and_out_unchanged()
    {
        Assert.Equal("true", Run("@bucket()->write('a.png', 'aGVsbG8=' as base64)\necho @bucket()->read('a.png') == ('aGVsbG8=' as base64)"));
        Assert.Equal("hello", server.Text("uploads", "a.png"));
    }

    [Fact]
    public void A_missing_object_reads_as_the_default()
    {
        Assert.Equal("none|", Run("echo @bucket()->read('nope.txt', default: 'none') + '|' + (@bucket()->read('nope.txt') ?? '')"));
    }

    [Fact]
    public void Exists_knows_objects_folders_and_the_bucket()
    {
        server.Put("uploads", "reports/june.pdf", "x");
        Assert.Equal("true true false true", Run("$b = @bucket()\necho \"{ $b->exists('reports/june.pdf') } { $b->exists('reports') } { $b->exists('july.pdf') } { $b->exists() }\""));
    }

    [Fact]
    public void List_pages_through_every_name_sorted()
    {
        foreach (string name in new[] { "b.txt", "a.txt", "c.json", "d.txt", "e.txt", "notes/x.txt", "notes/y.md" }) server.Put("uploads", name, name);
        Assert.Equal("[\"a.txt\",\"b.txt\",\"c.json\",\"d.txt\",\"e.txt\"]", Run("echo @bucket()->list()->convert(to: json)"));
        Assert.Equal("[\"a.txt\",\"b.txt\",\"d.txt\",\"e.txt\",\"notes/x.txt\"]", Run("echo @bucket()->list('*.txt', recursive)->convert(to: json)"));
        Assert.Equal("[\"notes/y.md\"]", Run("echo @bucket()->list('notes/*.md')->convert(to: json)"));
        Assert.Equal("[\"notes/y.md\"]", Run("echo @bucket()->list(/\\.md$/, recursive)->convert(to: json)"));
        Assert.Contains(server.Requests, r => r.Contains("continuation-token=", StringComparison.Ordinal));
    }

    [Fact]
    public void A_folder_reads_and_writes_inside_its_prefix()
    {
        Assert.Equal("[\"ann.png\"] avatars", Run("$avatars = @bucket()->folder('avatars')\n$avatars->write('ann.png', 'x')\necho \"{ $avatars->list()->convert(to: json) } { $avatars.prefix }\""));
        Assert.True(server.Has("uploads", "avatars/ann.png"));
    }

    [Fact]
    public void Delete_removes_an_object_or_a_folder()
    {
        server.Put("uploads", "drafts/a.txt", "a");
        server.Put("uploads", "drafts/b.txt", "b");
        server.Put("uploads", "keep.txt", "k");
        Assert.Equal("true false true", Run("$b = @bucket()\necho \"{ $b->delete('drafts') } { $b->delete('drafts') } { $b->delete('keep.txt') }\""));
        Assert.False(server.Has("uploads", "drafts/a.txt"));
        Assert.False(server.Has("uploads", "keep.txt"));
    }

    [Fact]
    public void Copy_and_move_refuse_to_overwrite_unless_told()
    {
        server.Put("uploads", "a.txt", "first");
        server.Put("uploads", "b.txt", "second");
        Assert.Contains("Add overwrite", Fails("@bucket()->copy('a.txt', 'b.txt')").Message);
        Run("@bucket()->copy('a.txt', 'b.txt', overwrite)\n@bucket()->move('a.txt', 'c.txt')");
        Assert.Equal("first", server.Text("uploads", "b.txt"));
        Assert.Equal("first", server.Text("uploads", "c.txt"));
        Assert.False(server.Has("uploads", "a.txt"));
    }

    [Fact]
    public void Clear_deletes_everything_in_the_folder_and_counts_it()
    {
        foreach (string name in new[] { "thumbs/1.png", "thumbs/2.png", "thumbs/3.png", "thumbs/4.png", "keep.txt" }) server.Put("uploads", name, name);
        Assert.Equal("4", Run("echo @bucket()->folder('thumbs')->clear()"));
        Assert.True(server.Has("uploads", "keep.txt"));
    }

    [Fact]
    public void Names_that_leave_the_bucket_are_refused()
    {
        Assert.Equal(ErrorTypes.Permission, Fails("echo @bucket()->read('../other.txt')").Type);
        Assert.Equal(ErrorTypes.Permission, Fails("echo @bucket()->read('/etc/passwd')").Type);
    }

    [Fact]
    public void A_missing_bucket_says_how_to_make_it_and_create_makes_it()
    {
        KScriptException e = Fails("@bucket('photos')->write('a.txt', 'x')");
        Assert.Contains("There is no bucket 'photos'", e.Message);
        Assert.Contains("create", e.Message);
        Assert.Equal("true", Run("@bucket('photos', create)->write('a.txt', 'x')\necho @bucket('photos')->exists('a.txt')"));
        Assert.True(server.HasBucket("photos"));
        // Asking again for a bucket that's there is fine.
        Assert.Equal("true", Run("echo @bucket('photos', create)->exists()"));
    }

    [Fact]
    public void A_wrong_secret_is_a_permission_error_that_names_the_setting()
    {
        File.WriteAllText(Path.Combine(project, "kscript.json"), server.Config(secret: "wrong"));
        KScriptException e = Fails("echo @bucket()->read('a.txt')");
        Assert.Equal(ErrorTypes.Permission, e.Type);
        Assert.Contains("storage.s3.secret", e.Message);
    }

    [Fact]
    public void Urls_are_plain_or_signed_for_a_while()
    {
        Func<DateTime> clock = S3Client.Clock;
        S3Client.Clock = () => new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
        try
        {
            Assert.Equal($"{server.Endpoint}/uploads/reports/june%202026.pdf", Run("echo @bucket()->url('reports/june 2026.pdf')"));
            string signed = Run("echo @bucket()->url('reports/june.pdf', expires: 1h)");
            Assert.StartsWith($"{server.Endpoint}/uploads/reports/june.pdf?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=minioadmin%2F20261210%2Fus-east-1%2Fs3%2Faws4_request&X-Amz-Date=20261210T090000Z&X-Amz-Expires=3600&", signed);
            Assert.Contains("X-Amz-Signature=", signed);
            Assert.Contains("at most", Fails("echo @bucket()->url('a.pdf', expires: 30d)").Message);
        }
        finally
        {
            S3Client.Clock = clock;
        }
    }

    [Fact]
    public void A_public_url_setting_is_used_for_plain_urls()
    {
        File.WriteAllText(Path.Combine(project, "kscript.json"), server.Config().Replace("\"bucket\"", "\"url\": \"https://files.example.com/\", \"bucket\"", StringComparison.Ordinal));
        Assert.Equal("https://files.example.com/avatars/ann.png", Run("echo @bucket()->url('avatars/ann.png')"));
    }

    [Fact]
    public void No_settings_says_where_they_go()
    {
        File.WriteAllText(Path.Combine(project, "kscript.json"), "{}");
        var output = new StringWriter(CultureInfo.InvariantCulture);
        var host = KScriptHost.ForText(output);
        host.HideEnvironment = true;
        var e = Assert.Throws<KScriptException>(() => new Interpreter(host).RunText("import KScript.Storage\n\necho @bucket()->exists()", Path.Combine(project, "app.kscript")));
        Assert.Equal(ErrorTypes.Config, e.Type);
        Assert.Contains("storage.s3", e.Message);
        Assert.Contains("AWS_ACCESS_KEY_ID", e.Message);
    }

    [Theory]
    [InlineData("Uploads")]
    [InlineData("ab")]
    [InlineData("my_files")]
    public void Bucket_names_s3_refuses_are_refused_here(string name) =>
        Assert.Contains("can't be a bucket's name", Fails($"echo @bucket('{name}')->exists()").Message);

    [Fact]
    public void Virtual_hosted_addresses_are_used_for_aws()
    {
        var settings = new S3Settings { Key = "k", Secret = "s", Bucket = "my-app", Region = "eu-west-2", PathStyle = false };
        Assert.Equal("https://my-app.s3.eu-west-2.amazonaws.com/a/b%20c.txt", new S3Client(settings).Address("a/b c.txt"));
        var minio = new S3Settings { Key = "k", Secret = "s", Bucket = "my-app", Endpoint = new Uri("http://minio:9000"), PathStyle = true };
        Assert.Equal("http://minio:9000/my-app/a.txt", new S3Client(minio).Address("a.txt"));
    }
}
