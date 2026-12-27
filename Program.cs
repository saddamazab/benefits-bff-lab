using Benefits;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
string role = config["ROLE"] ?? "bff";
int port = role switch
{
    "bff" => 5190,
    "catalogue" => 5191,
    "enrollment" => 5192,
    _ => throw new ArgumentException("ROLE must be bff, catalogue or enrollment.")
};
if (string.IsNullOrEmpty(config["urls"]))
    builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

if (role == "bff")
{
    Register("catalogue", config["CATALOGUE_URL"] ?? "http://127.0.0.1:5191");
    Register("enrollment", config["ENROLLMENT_URL"] ?? "http://127.0.0.1:5192");
}

var app = builder.Build();
app.MapGet("/health", () => new { role });
switch (role)
{
    case "catalogue":
        Catalogue.Map(app);
        break;
    case "enrollment":
        Enrollment.Map(app, Setting("LAB_DELAY_MS", 0, 0, 10_000));
        break;
    case "bff":
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'";
            await next(context);
        });
        Asset("/", "index.html", "text/html");
        Asset("/screen.js", "screen.js", "text/javascript");
        Asset("/styles.css", "styles.css", "text/css");
        Overview.Map(app, Setting("BUDGET_MS", 900, 100, 5_000));
        break;
}
await app.RunAsync();

void Register(string name, string address)
{
    if (!Uri.TryCreate(address, UriKind.Absolute, out var origin) ||
        origin.Scheme is not ("http" or "https") || origin.UserInfo.Length > 0 ||
        origin.PathAndQuery != "/" || origin.Fragment.Length > 0)
        throw new ArgumentException($"Expected an HTTP origin for {name}.");

    builder.Services.AddHttpClient(name, client =>
    {
        client.BaseAddress = origin;
        client.Timeout = Timeout.InfiniteTimeSpan; // One linked budget covers both calls.
        client.MaxResponseContentBufferSize = 64 * 1024;
    }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });
}

int Setting(string key, int fallback, int min, int max)
{
    string? raw = config[key];
    if (raw is null) return fallback;
    if (int.TryParse(raw, out int value) && min <= value && value <= max) return value;
    throw new ArgumentException($"{key} must be an integer between {min} and {max}.");
}

void Asset(string path, string file, string type)
{
    using var stream = typeof(Program).Assembly.GetManifestResourceStream($"Benefits.{file}")
        ?? throw new InvalidOperationException($"Missing resource {file}.");
    using var buffer = new MemoryStream();
    stream.CopyTo(buffer);
    var bytes = buffer.ToArray();
    app.MapGet(path, () => Results.Bytes(bytes, type + "; charset=utf-8"));
}
