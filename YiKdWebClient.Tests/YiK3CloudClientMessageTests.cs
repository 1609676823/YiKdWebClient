using System.Net;
using System.Net.Sockets;
using YiKdWebClient.Model;
using YiKdWebClient.Tests.TestInfrastructure;

namespace YiKdWebClient.Tests;

public class YiK3CloudClientMessageTests
{
    private const string LoggedIn = "{\"LoginResultType\":1}";
    private const string Success = "{\"ok\":true}";

    [Theory]
    [InlineData(LoginType.LoginByAppSecret)]
    [InlineData(LoginType.ValidateLogin)]
    [InlineData(LoginType.LoginBySimplePassport)]
#pragma warning disable CS0618
    [InlineData(LoginType.ValidateUserEnDeCode)]
#pragma warning restore CS0618
    [InlineData(LoginType.LoginBySignSHA256)]
    [InlineData(LoginType.LoginBySignSHA1)]
    public void Login_keeps_each_request_paired_with_its_response(LoginType mode)
    {
        const string nextLogin = "{\"LoginResultType\":1,\"Message\":\"second\"}";
        var count = 0;
        using var server = new LoopbackHttpServer(_ =>
            new TestHttpResponse(Body: ++count == 1 ? LoggedIn : nextLogin));
        using var client = CreateClient(server);
        client.LoginType = mode;
        client.validateLoginSettingsModel = new ValidateLoginSettingsModel(server.K3CloudUrl)
        {
            DbId = "db", UserName = "user", Password = "password"
        };
        client.LoginBySimplePassportModel = new LoginBySimplePassportModel(server.K3CloudUrl)
        {
            bySimplePassportType = BySimplePassportType.ForBase64,
            SimplePassportForBase64 = "AQIDBA=="
        };

        var first = client.Login();
        client.AppSettingsModel.XKDApiLCID = "1033";
        client.validateLoginSettingsModel.lcid = 1033;
        client.LoginBySimplePassportModel.Lcid = 1033;
        var second = client.Login();

        var requests = server.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.NotEqual(requests[0].Body, requests[1].Body);
        Assert.Equal(requests[0].Body, first.RealRequestBody);
        Assert.Equal(LoggedIn, first.RealResponseBody);
        Assert.Equal(requests[1].Body, second.RealRequestBody);
        Assert.Equal(nextLogin, second.RealResponseBody);
        Assert.NotSame(first, second);
        Assert.Same(second, client.ReturnLoginWebModel);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Http_error_records_only_the_new_request_and_reuses_manual_login(bool executeOperation)
    {
        using var server = new LoopbackHttpServer(request =>
        {
            if (request.PathAndQuery.Contains("AuthService."))
            {
                return new TestHttpResponse(Body: LoggedIn,
                    Headers: new Dictionary<string, string> { ["Set-Cookie"] = "session=abc; Path=/" });
            }

            return request.PathAndQuery.Contains(".View.")
                ? new TestHttpResponse(Body: Success)
                : new TestHttpResponse(StatusCode: 500, Body: "failed");
        });
        using var client = CreateClient(server);
        var login = client.Login();
        Assert.Equal(Success, client.View("FIRST", "{}", false, false));
        var first = client.ReturnOperationWebModel;

        var error = executeOperation
            ? client.ExecuteOperation("SECOND", "Forbid", "{}", false, false)
            : client.Save("SECOND", "{}", false, false);
        var second = client.ReturnOperationWebModel;

        Assert.Contains("500", error);
        var requests = server.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.Same(login, client.ReturnLoginWebModel);
        Assert.Same(login.Cookie, client.Cookie);
        Assert.Contains("session=abc", requests[1].Headers["Cookie"]);
        Assert.Contains("session=abc", requests[2].Headers["Cookie"]);
        Assert.EndsWith(requests[2].PathAndQuery, second.RequestUrl);
        Assert.Equal(requests[2].Body, second.RealRequestBody);
        Assert.Empty(second.RealResponseBody);
        Assert.NotSame(first, second);
        Assert.EndsWith(requests[1].PathAndQuery, first.RequestUrl);
        Assert.Equal(requests[1].Body, first.RealRequestBody);
        Assert.Equal(Success, first.RealResponseBody);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rejected_auto_login_leaves_a_new_empty_operation_record(bool executeOperation)
    {
        const string rejected = "{\"LoginResultType\":0,\"Message\":\"denied\"}";
        var logins = 0;
        using var server = new LoopbackHttpServer(request =>
            request.PathAndQuery.Contains("AuthService.")
                ? new TestHttpResponse(Body: ++logins == 1 ? LoggedIn : rejected)
                : new TestHttpResponse(Body: Success));
        using var client = CreateClient(server);
        Assert.Equal(Success, client.View("FIRST", "{}", true, false));
        var first = client.ReturnOperationWebModel;

        var result = executeOperation
            ? client.ExecuteOperation("SECOND", "Forbid", "{}", true, false)
            : client.Save("SECOND", "{}", true, false);
        var second = client.ReturnOperationWebModel;

        Assert.Equal(rejected, result);
        Assert.Equal(rejected, client.ReturnLoginWebModel.RealResponseBody);
        var requests = server.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.Contains("AuthService.", requests[2].PathAndQuery);
        Assert.Empty(second.RequestUrl);
        Assert.Empty(second.RealRequestBody);
        Assert.Empty(second.RealResponseBody);
        Assert.NotSame(first, second);
        Assert.Equal(requests[1].Body, first.RealRequestBody);
        Assert.Equal(Success, first.RealResponseBody);
    }

    [Fact]
    public void Header_signed_request_timeout_does_not_reuse_the_previous_response()
    {
        using var server = new LoopbackHttpServer();
        using var client = TestClientFactory.CreateApiHeaderClient(server.K3CloudUrl);
        var login = client.ReturnLoginWebModel;
        Assert.Equal(Success, client.View("FIRST", "{}", true, false));
        var first = client.ReturnOperationWebModel;

        // Keep the TCP port open without sending an HTTP response.
        using var stalled = new TcpListener(IPAddress.Loopback, 0);
        stalled.Start();
        client.AppSettingsModel.XKDApiServerUrl = $"http://{stalled.LocalEndpoint}/k3cloud/";
        client.Timeout = TimeSpan.FromMilliseconds(250);
        var error = client.View("SECOND", "{}", true, false);

        Assert.NotEmpty(error);
        Assert.NotEqual(Success, error);
        Assert.Same(login, client.ReturnLoginWebModel);
        Assert.StartsWith(client.AppSettingsModel.XKDApiServerUrl, client.ReturnOperationWebModel.RequestUrl);
        Assert.Contains("SECOND", client.ReturnOperationWebModel.RealRequestBody);
        Assert.Empty(client.ReturnOperationWebModel.RealResponseBody);
        Assert.NotSame(first, client.ReturnOperationWebModel);
        Assert.Equal(server.SingleRequest().Body, first.RealRequestBody);
        Assert.Equal(Success, first.RealResponseBody);
    }

    private static YiK3CloudClient CreateClient(LoopbackHttpServer server) => new()
    {
        AppSettingsModel = TestClientFactory.CreateSettings(server.K3CloudUrl),
        Timeout = TimeSpan.FromSeconds(5)
    };
}
