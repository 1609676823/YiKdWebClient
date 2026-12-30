using System.Net;
using System.Net.Sockets;
using YiKdWebClient.CommonService;
using YiKdWebClient.ComWebHelper;
using YiKdWebClient.SSO;
using YiKdWebClient.Tests.TestInfrastructure;

namespace YiKdWebClient.Tests;

public class HttpSynchronizationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Http_helpers_return_before_the_reply_without_capturing_the_caller_context(bool useSsoHelper)
    {
        // Hold the reply until the caller gets its Task. Bound the wait even if blocking is reintroduced.
        using var reply = new ManualResetEventSlim();
        using var server = new LoopbackHttpServer(_ => reply.Wait(TimeSpan.FromSeconds(5))
            ? new TestHttpResponse(Body: "response")
            : new TestHttpResponse(500, "Caller did not return a task"));
        var context = new RecordingContext();
        var previous = SynchronizationContext.Current;
        Task<string> request;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var timeout = TimeSpan.FromSeconds(10);
            request = useSsoHelper
                ? new WebHelper { Timeout = timeout }.SendHttpRequestAsync(server.RootUrl)
                : new WebHelperServices { Timeout = timeout }.SendHttpRequestAsync(server.RootUrl);
            Assert.False(request.IsCompleted);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            reply.Set();
        }

        Assert.Equal("response", await request);
        Assert.Equal(0, context.PostCount);
    }

    [Fact]
    public void Save_and_sso_logout_do_not_post_back_to_the_blocked_caller()
    {
        using var server = new LoopbackHttpServer(request =>
            request.PathAndQuery.Contains("AuthService.LoginByAppSecret", StringComparison.Ordinal)
                ? new TestHttpResponse(Body: "{\"LoginResultType\":1}")
                : new TestHttpResponse(Body: "ok"));
        using var client = new YiK3CloudClient
        {
            AppSettingsModel = TestClientFactory.CreateSettings(server.K3CloudUrl),
            Timeout = TimeSpan.FromSeconds(5)
        };
        var logout = new SSOLogoutObject { RequestLogoutUrl = server.RootUrl + "logout", ap0 = "{}" };
        var context = new RecordingContext();
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            Assert.Equal("ok", client.Save("TEST_Form", "{}"));
            Assert.Equal("ok", new SSOHelper().SSOExcuteLogout(logout));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.Equal(0, context.PostCount);
        Assert.Equal(4, server.Requests.Count);
    }

    [Fact]
    public void GetDataCenterList_returns_the_http_error_as_text_without_an_aggregate_wrapper()
    {
        using var server = new LoopbackHttpServer(_ => new TestHttpResponse(500, "failure"));
        using var client = TestClientFactory.CreateApiHeaderClient(server.K3CloudUrl);
        using var failedResponse = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var httpError = Assert.Throws<HttpRequestException>(() => failedResponse.EnsureSuccessStatusCode());

        Assert.Equal(httpError.Message, client.GetDataCenterList());
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Json_request_timeout_propagates_cancellation_without_an_aggregate_exception()
    {
        using var stalled = new TcpListener(IPAddress.Loopback, 0);
        stalled.Start();
        var helper = new WebHelperServices { Timeout = TimeSpan.FromMilliseconds(250) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            helper.SendHttpRequestAsync($"http://{stalled.LocalEndpoint}/"));
    }

    private sealed class RecordingContext : SynchronizationContext
    {
        private int _postCount;
        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            // Forward to the thread pool so a regression fails the assertion instead of deadlocking the test.
            Interlocked.Increment(ref _postCount);
            base.Post(callback, state);
        }
    }
}
