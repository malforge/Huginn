using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

/// <summary>
/// A request that gets no answer in time fails as a timeout, not as a cancellation, so a poll
/// loop reports it and polls again instead of taking it for shutdown.
/// </summary>
public sealed class TimedHttpTests
{
    private sealed class NeverAnswers : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    private static HttpClient Client() => new(new NeverAnswers()) { Timeout = TimeSpan.FromMilliseconds(100) };

    [Fact]
    public async Task No_answer_in_time_is_a_timeout()
    {
        using HttpClient http = Client();

        TimeoutException ex = await Assert.ThrowsAsync<TimeoutException>(
            () => http.GetTimedAsync("https://example.invalid/a", CancellationToken.None));

        Assert.Contains("https://example.invalid/a", ex.Message);
    }

    [Fact]
    public async Task Stopping_is_still_a_cancellation()
    {
        using HttpClient http = new(new NeverAnswers()) { Timeout = TimeSpan.FromSeconds(30) };
        using CancellationTokenSource stop = new(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => http.GetTimedAsync("https://example.invalid/a", stop.Token));
    }

    [Fact]
    public async Task A_sent_request_without_an_answer_is_a_timeout_too()
    {
        using HttpClient http = Client();
        using HttpRequestMessage request = new(HttpMethod.Post, "https://example.invalid/query");

        await Assert.ThrowsAsync<TimeoutException>(() => http.SendTimedAsync(request, CancellationToken.None));
    }
}
