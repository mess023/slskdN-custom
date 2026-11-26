// <copyright file="HTMLRewriteMiddlewareTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Common.Middleware;

using System.IO;
using System.Text;
using Microsoft.AspNetCore.Http;
using slskd;
using Xunit;

public class HTMLRewriteMiddlewareTests
{
    private const string Page = "<html><head><link href=\"./swagger-ui.css\"></head><body></body></html>";

    [Theory]
    [InlineData("/swagger/index.html")]
    [InlineData("/swagger")]
    [InlineData("/Swagger/index.html")]
    [InlineData("/api/v0/options")]
    public async Task InvokeAsync_SwaggerAndApiPages_AreServedUnchanged(string path)
    {
        // The <base href="/"> injected for the web UI makes Swagger UI load ./swagger-ui.css from the site root: a white page.
        Assert.Equal(Page, await ServeAsync(path));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/swaggerish")]
    public async Task InvokeAsync_WebUiPages_AreStillRewritten(string path)
    {
        Assert.Contains("<head><base href=\"/\" />", await ServeAsync(path));
    }

    private static async Task<string> ServeAsync(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Request.Headers.Accept = "text/html";
        context.Response.Body = new MemoryStream();

        var middleware = new HTMLRewriteMiddleware(
            async downstream =>
            {
                downstream.Response.StatusCode = 200;
                await downstream.Response.WriteAsync(Page);
            },
            "<head>",
            "<head><base href=\"/\" />");

        await middleware.InvokeAsync(context);

        context.Response.Body.Seek(0, SeekOrigin.Begin);
        return await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync();
    }
}
