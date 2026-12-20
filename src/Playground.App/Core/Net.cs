using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Playground.App.Core;

public static class Net
{
    public static readonly HttpClient Client = Create();

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        WriteIndented = false,
    };

    static HttpClient Create()
    {
        var c = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PlaygroundDotNet", "1.0"));
        return c;
    }
}
