using System.Net;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MimeKit;
using TMailSharp.Configuration;
using TMailSharp.Services;

namespace TMailSharp.Tests;

public sealed partial class MailAppTests
{
    // A 198 x 198 PNG encoding "TMailSharp test".
    private const string QrPng = "iVBORw0KGgoAAAANSUhEUgAAAMYAAADGAQAAAACh4MLwAAABGUlEQVR4nO2Xy43DMAxEB1ABLEmtqyQVQICLGcobI6vcshAPFgxD4bsw/AxpxIfjeMgTg3+pA/D0Njstkz9aGdJo6DF1Fy9EJtrsbuE22uz8B8UI/dWlIIGFK+e1iLItG2JTByfJb5fo2fbPMZJH2e473TlJmhIOMKIOwO6xPkyodsY3nZU56hAlvGXabYlfEdIm0lm34XS/EIHR34xr6l8dItkbju6KK/u4DAkpMYsxhtu4RbQEUarT/atdahCFEyxDCQyHWxmympiNMrKP65CcZrCRMw14dfBxsrZOlmFOj7cN5SjJze6SGdiIYoQbsSbtdls/TvIe8dfrc2R95XCty6WgDllbZ1BjaL7pznGyPQ95YhDfj8EPnaZ+3rCEfxYAAAAASUVORK5CYII=";

    private async Task<string> DeliverHtml(HttpClient client, BodyBuilder body)
    {
        var mailbox = await CreateMailbox(client);
        var address = mailbox.GetProperty("address").GetString()!;
        using var mime = new MimeMessage();
        mime.From.Add(MailboxAddress.Parse("orders@example.com"));
        mime.To.Add(MailboxAddress.Parse(address));
        mime.Body = body.ToMessageBody();
        using var output = new MemoryStream();
        await mime.WriteToAsync(output);
        var processor = _factory.Services.GetRequiredService<MailProcessor>();
        Assert.Equal(1, await processor.DeliverAsync(output.ToArray(), [address], default));
        var path = $"/inbox/mailboxes/{mailbox.GetProperty("id").GetString()}/messages";
        var listing = await Json(await client.GetAsync(path));
        var message = Assert.Single(listing.GetProperty("messages").EnumerateArray());
        return $"{path}/{message.GetProperty("id").GetString()}";
    }

    [Fact]
    public async Task EmbeddedQrCodesSurviveMimeDeliveryAndRenderWithoutNetworkAccess()
    {
        using var client = await Client();
        var body = new BodyBuilder
        {
            HtmlBody = $"""
                <img src="CID:activation%40example.com" alt="Activation QR" onerror="bad()" srcset="https://tracker.example">
                <img src="data:image/png;base64,{QrPng}">
                <img src="images/qr.png">
                """,
            TextBody = "Scan your code."
        };
        var qr = body.LinkedResources.Add("qr.png", Convert.FromBase64String(QrPng));
        qr.ContentId = "activation@example.com";
        qr.ContentLocation = new Uri("images/qr.png", UriKind.Relative);
        var path = await DeliverHtml(client, body);
        var detail = await Json(await client.GetAsync(path));
        Assert.Empty(detail.GetProperty("attachments").EnumerateArray());
        Assert.Equal("Scan your code.", detail.GetProperty("textBody").GetString()!.Trim());
        using var response = await client.GetAsync(path + "/content");
        var html = await response.Content.ReadAsStringAsync();
        using var document = new HtmlParser().ParseDocument(html);
        var images = document.QuerySelectorAll("img");
        Assert.Equal(3, images.Length);
        Assert.All(images, image => Assert.Equal("data:image/png;base64," + QrPng, image.GetAttribute("src")));
        Assert.Equal("Activation QR", images[0].GetAttribute("alt"));
        Assert.DoesNotContain("onerror", html);
        Assert.DoesNotContain("tracker.example", html);
        Assert.Contains("img-src data:;", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task RepeatedReferencesRespectImageBudgetAndKeepOriginalAttachment()
    {
        const int limit = 1024;
        var body = new BodyBuilder
        {
            HtmlBody = string.Concat(Enumerable.Repeat("""<img src="cid:qr@example.com" alt="Code">""", 10))
        };
        var bytes = Convert.FromBase64String(QrPng);
        body.Attachments.Add("qr.png", bytes).ContentId = "qr@example.com";
        using var mime = new MimeMessage { Body = body.ToMessageBody() };
        var processor = new MailProcessor(Store, Options.Create(new MailOptions { MaxMessageBytes = limit }));
        var message = await processor.ParseAsync(mime, default);
        using var document = new HtmlParser().ParseDocument(message.HtmlBody);
        Assert.Equal(limit / ("data:image/png;base64," + QrPng).Length, document.QuerySelectorAll("img").Length);
        Assert.Contains("Code", document.Body!.TextContent);
        Assert.Equal(bytes, Assert.Single(message.Attachments).Content);
    }

    [Fact]
    public async Task HostedQrCodesRequireExplicitOptInForEachView()
    {
        using var client = await Client();
        using var stranger = await Client();
        var path = await DeliverHtml(client, new BodyBuilder
        {
            HtmlBody = """<img src="https://images.example/qr?id=1&amp;key=2" alt="Scan me" onload="bad()">"""
        });
        var detail = await Json(await client.GetAsync(path));
        Assert.True(detail.GetProperty("hasRemoteImages").GetBoolean());
        Assert.DoesNotContain("images.example", detail.GetRawText());
        var optIn = path + "/content?remote=1";
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(optIn)).StatusCode);
        using var allowed = await client.GetAsync(optIn);
        var html = await allowed.Content.ReadAsStringAsync();
        using var document = new HtmlParser().ParseDocument(html);
        var image = Assert.Single(document.QuerySelectorAll("img"));
        Assert.Equal("https://images.example/qr?id=1&key=2", image.GetAttribute("src"));
        Assert.Equal("Scan me", image.GetAttribute("alt"));
        Assert.False(image.HasAttribute("onload"));
        Assert.Contains("img-src data: https:;", Assert.Single(allowed.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("no-referrer", Assert.Single(allowed.Headers.GetValues("Referrer-Policy")));
        using var blocked = await client.GetAsync(path + "/content");
        Assert.DoesNotContain("images.example", await blocked.Content.ReadAsStringAsync());
        Assert.Contains("img-src data:;", Assert.Single(blocked.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task MalformedOrUnsafeImagesAndNonImageDataLinksAreRemoved()
    {
        using var client = await Client();
        var body = new BodyBuilder
        {
            HtmlBody = """
                <p src="https://tracker.example">Keep this.</p>
                <img src="cid:missing"><img src="cid:fake@example.com">
                <img src="data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=">
                <img src="data:image/png;base64,PHN2Zz48L3N2Zz4="><img src="data:image/png;base64,!">
                <img src="javascript:bad()"><img src="file:///local"><img src="/relative">
                <img src="http://insecure.example"><a href="data:text/html,bad">link</a>
                <a href="cid:fake@example.com">file</a>
                """
        };
        body.LinkedResources.Add("fake.png", "<svg></svg>"u8.ToArray()).ContentId = "fake@example.com";
        var path = await DeliverHtml(client, body);
        var detail = await Json(await client.GetAsync(path));
        var html = detail.GetProperty("htmlBody").GetString()!;
        Assert.Contains("Keep this.", html);
        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("tracker.example", html);
        Assert.DoesNotContain("href=", html);
        Assert.False(detail.GetProperty("hasRemoteImages").GetBoolean());
    }
}
