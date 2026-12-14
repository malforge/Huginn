using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Huginn.Services;

/// <summary>
/// Requests whose <see cref="HttpClient.Timeout"/> fails as a <see cref="TimeoutException"/>.
/// </summary>
/// <remarks>
/// HttpClient reports its own timeout as a <see cref="TaskCanceledException"/>, which every
/// caller here reads as the service stopping: a poll loop that sees one ends for good, without a
/// word. A timeout is an ordinary failure, to be reported and tried again on the next poll.
/// </remarks>
public static class TimedHttp
{
    public static async Task<HttpResponseMessage> GetTimedAsync(this HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            return await http.GetAsync(url, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw TimedOut(http, url, ex);
        }
    }

    public static async Task<HttpResponseMessage> SendTimedAsync(this HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw TimedOut(http, request.RequestUri?.ToString() ?? "", ex);
        }
    }

    private static TimeoutException TimedOut(HttpClient http, string url, Exception inner)
    {
        Log.Error($"  → no answer within {http.Timeout.TotalSeconds:0}s");
        return new TimeoutException($"No answer within {http.Timeout.TotalSeconds:0}s from {url}", inner);
    }
}
