using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

using System.Text;
using System.Threading.Tasks;

namespace YiKdWebClient.CommonService
{
    /// <summary>
    /// 发送金蝶 WebAPI 的 JSON 请求，并记录响应头和会话 Cookie。
    /// </summary>
    public class WebHelperServices
    {
        /// <summary>
        /// 
        /// </summary>
        public CookieContainer cookies = new CookieContainer();

        /// <summary>
        /// 
        /// </summary>
        public Dictionary<string, string> RequestHeaders = new Dictionary<string, string>();

        /// <summary>
        /// 
        /// </summary>
        public HttpResponseHeaders? ResponseHeaders = null;

        /// <summary>
        /// 
        /// </summary>
        public HttpMethod HttpMethod = HttpMethod.Post;

        /// <summary>
        /// 
        /// </summary>
        public TimeSpan Timeout = System.Threading.Timeout.InfiniteTimeSpan;

        /// <summary>同步发送 JSON 请求，供登录、业务操作和注销等同步接口使用。</summary>
        /// <remarks>在此处等待 HTTP 请求完成，业务层无需直接处理异步任务。</remarks>
        internal string SendHttpRequest(string url, string postData = "")
        {
            return SendHttpRequestAsync(url, postData).GetAwaiter().GetResult();
        }

        /// <summary>异步发送 JSON 请求，返回 UTF-8 响应正文。</summary>
        /// <remarks>同步入口会阻塞调用线程，因此内部等待不应依赖调用方的同步上下文。</remarks>
        public async Task<string> SendHttpRequestAsync(string url, string postData = "")
        {
            var handler = new HttpClientHandler();
            if (cookies.Count > 0)
            {
                handler.CookieContainer = cookies;
            }

            using var client = new HttpClient(handler);
            client.DefaultRequestHeaders.Clear();
            client.DefaultRequestHeaders.Add("Accept-Charset", "utf-8");
            client.Timeout = Timeout;

            using var request = new HttpRequestMessage(HttpMethod, new Uri(url))
            {
                Content = new StringContent(postData, Encoding.UTF8, "application/json")
            };

            foreach (var header in RequestHeaders)
            {
                client.DefaultRequestHeaders.Add(header.Key, header.Value);
                request.Headers.Add(header.Key, header.Value);
            }

            using var response = await client.SendAsync(request).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            byte[] responseBytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            ResponseHeaders = response.Headers;
            cookies = handler.CookieContainer;
            return Encoding.UTF8.GetString(responseBytes);
        }
    }
}
