using System.Text.Json.Nodes;

namespace FinancialAppApi.Services;

internal static class PersonalApiSpecification
{
    public const string Path = "/api/personal-api/openapi.json";

    public static IResult Get(HttpContext http, IConfiguration configuration, IWebHostEnvironment environment)
    {
        using var stream = typeof(PersonalApiSpecification).Assembly.GetManifestResourceStream("PersonalApi.openapi.json")!;
        var document = JsonNode.Parse(stream)!.AsObject();
        var configured = configuration["PersonalApi:PublicOrigin"] ?? configuration["PublicOrigin"];
        if (Uri.TryCreate(configured, UriKind.Absolute, out var origin) &&
            (origin.Scheme == "https" || (origin.Scheme == "http" && environment.IsDevelopment())) &&
            string.IsNullOrEmpty(origin.UserInfo))
        {
            configured = origin.GetLeftPart(UriPartial.Authority);
        }
        else
        {
            var scheme = environment.IsProduction() ? "https" : http.Request.Scheme;
            configured = scheme + "://" + http.Request.Host.ToUriComponent();
        }

        document["servers"] = new JsonArray(new JsonObject { ["url"] = configured });
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json(document);
    }
}
