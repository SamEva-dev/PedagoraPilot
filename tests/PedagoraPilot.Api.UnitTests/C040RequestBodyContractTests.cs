using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using PedagoraPilot.Api.Middleware;
using PedagoraPilot.Application.Common.Errors;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class C040RequestBodyContractTests
{
    [Theory]
    [InlineData(StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status413PayloadTooLarge)]
    public async Task Rejected_request_body_preserves_status_without_internal_details(int status)
    {
        using var body = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = body;
        var middleware = new ExceptionHandlingMiddleware(
            _ => Task.FromException(new BadHttpRequestException("private transport detail", status)),
            NullLogger<ExceptionHandlingMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(status, context.Response.StatusCode);
        body.Position = 0;
        using var json = await JsonDocument.ParseAsync(body);
        Assert.Equal(ErrorKeys.ValidationFailed, json.RootElement.GetProperty("code").GetString());
        Assert.Equal(status, json.RootElement.GetProperty("status").GetInt32());
        Assert.DoesNotContain("private transport detail", json.RootElement.ToString());
    }

    [Fact]
    public async Task Disconnected_client_does_not_receive_a_new_error_body()
    {
        using var body = new MemoryStream();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var context = new DefaultHttpContext { RequestAborted = cancellation.Token };
        context.Response.Body = body;
        var middleware = new ExceptionHandlingMiddleware(
            _ => Task.FromException(new BadHttpRequestException("Unexpected end of request content.", 400)),
            NullLogger<ExceptionHandlingMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(0L, body.Length);
    }
}
