using BusinessOS.Infrastructure.Files;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace BusinessOS.Tests.Unit;

// Regression: photos sent to Instagram from a dev machine failed ("error while uploading the attachment"):
// Meta was given a https://localhost:7129/uploads/... link it cannot reach. Links for outside services use
// PUBLIC_URL (the tunnel); links for the browser keep using the request's own host.
public class LocalDiskExternalUrlTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "bos-uploads-" + Guid.NewGuid().ToString("N"));

    private sealed class Env(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private LocalDiskFileStorageService Make(string? publicUrl)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("localhost", 7129);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["PUBLIC_URL"] = publicUrl }).Build();
        return new LocalDiskFileStorageService(new Env(root), new HttpContextAccessor { HttpContext = context }, config);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Outside_services_get_the_public_url_the_browser_keeps_localhost()
    {
        var storage = Make("https://abc.ngrok.app/");

        Assert.Equal("https://abc.ngrok.app/uploads/c1/a%20b.jpg", storage.GetExternalDownloadUrl("c1/a b.jpg"));
        Assert.Equal("https://localhost:7129/uploads/c1/a%20b.jpg", storage.GetPresignedDownloadUrl("c1/a b.jpg"));
    }

    // Regression: images that arrived by webhook (no HTTP request) got a PUBLIC_URL link; a free ngrok tunnel
    // answers browsers with an HTML warning page, so the chat showed "File unavailable" until a reload.
    [Fact]
    public void Background_links_for_the_browser_use_the_apis_own_address_not_the_tunnel()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PUBLIC_URL"] = "https://abc.ngrok.app",
            ["ASPNETCORE_URLS"] = "http://localhost:5129;https://localhost:7129",
        }).Build();
        var storage = new LocalDiskFileStorageService(new Env(root), new HttpContextAccessor(), config);

        Assert.Equal("https://localhost:7129/uploads/c1/x.jpg", storage.GetPresignedDownloadUrl("c1/x.jpg"));
        Assert.Equal("https://abc.ngrok.app/uploads/c1/x.jpg", storage.GetExternalDownloadUrl("c1/x.jpg"));
    }

    [Fact]
    public void Without_a_public_url_it_falls_back_to_the_request_host()
    {
        Assert.Equal("https://localhost:7129/uploads/c1/x.jpg", Make(null).GetExternalDownloadUrl("c1/x.jpg"));
    }
}
