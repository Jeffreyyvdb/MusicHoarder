using System.Reflection;
using System.Reflection.Emit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Composition;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// The API's real route table, built by calling every <c>Map…Endpoints</c> method that
/// <see cref="WebApplicationExtensions.MapMusicHoarderEndpoints"/> calls (read from its IL, so a new
/// group is picked up without editing this file), plus the real ASP.NET Core endpoint router over
/// it, so a request path can be resolved to the endpoint production would run.
/// </summary>
internal static class RouteTable
{
    internal sealed record Route(RouteEndpoint Endpoint, IReadOnlyList<string> Methods, string Pattern, string SamplePath)
    {
        public override string ToString() => $"{string.Join(",", Methods)} {Pattern}";
    }

    private static readonly Lazy<(List<Route> Routes, List<MethodInfo> MapCalls, RequestDelegate Router)> Built = new(Build);

    internal static IReadOnlyList<Route> Routes => Built.Value.Routes;
    internal static IReadOnlyList<MethodInfo> MapCalls => Built.Value.MapCalls;

    internal static readonly object HandlerEntered = new();

    internal static readonly string[] Verbs = ["GET", "HEAD", "OPTIONS", "POST", "PUT", "PATCH", "DELETE"];

    internal static bool IsSafe(string verb) => verb is "GET" or "HEAD" or "OPTIONS";

    internal static Route? Resolve(string method, string path)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = new PathString(path);
        Built.Value.Router(http).GetAwaiter().GetResult();
        var ep = http.Items["ep"] as Endpoint;
        if (ep is not RouteEndpoint re) return null;
        var key = Key(re);
        return Routes.SingleOrDefault(r => Key(r.Endpoint) == key);
    }

    private static (List<Route>, List<MethodInfo>, RequestDelegate) Build()
    {
        var mapAll = typeof(WebApplicationExtensions).GetMethod(nameof(WebApplicationExtensions.MapMusicHoarderEndpoints))!;
        var calls = Il.Read(mapAll)
            .Where(i => i.Op == OpCodes.Call && i.Operand is MethodInfo)
            .Select(i => (MethodInfo)i.Operand!)
            .ToList();

        var builder = WebApplication.CreateSlimBuilder();
        var app = builder.Build();
        var routes = new AnyServiceRouteBuilder(app.Services);
        var group = routes.MapGroup("");
        ((IEndpointConventionBuilder)group).Finally(builder =>
        {
            if (builder is RouteEndpointBuilder route)
                route.FilterFactories.Add((_, next) => invocation =>
                {
                    invocation.HttpContext.Items[HandlerEntered] = true;
                    return next(invocation);
                });
        });
        foreach (var call in calls)
            call.Invoke(null, [group]);

        var endpoints = routes.DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToList();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRouting();
        services.AddSingleton(new System.Diagnostics.DiagnosticListener("invariants"));
        var app2 = new ApplicationBuilder(services.BuildServiceProvider());
        app2.UseRouting();
        app2.Use(_ => ctx =>
        {
            ctx.Items["ep"] = ctx.GetEndpoint();
            return Task.CompletedTask;
        });
        app2.UseEndpoints(e =>
        {
            foreach (var ds in routes.DataSources) e.DataSources.Add(ds);
        });
        var router = app2.Build();

        var list = endpoints.Select(e => new Route(
            e,
            e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.ToList() ?? ["*"],
            Normalize(e.RoutePattern.RawText ?? ""),
            Sample(e.RoutePattern))).ToList();
        return (list, calls, router);
    }

    private static string Key(RouteEndpoint e) =>
        $"{e.RoutePattern.RawText}|{string.Join(",", e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"])}";

    internal static string Normalize(string pattern)
    {
        var p = "/" + pattern.Trim('/');
        return p;
    }

    private static string Sample(RoutePattern pattern)
    {
        var segments = new List<string>();
        foreach (var segment in pattern.PathSegments)
        {
            var text = "";
            foreach (var part in segment.Parts)
            {
                text += part switch
                {
                    RoutePatternLiteralPart l => l.Content,
                    RoutePatternSeparatorPart s => s.Content,
                    RoutePatternParameterPart p => SampleValue(p),
                    _ => throw new InvalidOperationException(),
                };
            }
            segments.Add(text);
        }
        return "/" + string.Join("/", segments);
    }

    private static string SampleValue(RoutePatternParameterPart p)
    {
        var constraints = p.ParameterPolicies.Select(x => x.Content ?? "").ToList();
        if (constraints.Any(c => c.StartsWith("int") || c.StartsWith("long") || c.StartsWith("min") || c.StartsWith("range"))) return "7";
        if (constraints.Any(c => c.StartsWith("guid"))) return "0a1b2c3d-4e5f-4a6b-8c9d-e0f1a2b3c4d5";
        if (constraints.Any(c => c.StartsWith("bool"))) return "true";
        if (p.IsCatchAll) return "x/y";
        return "tok" + p.Name;
    }

    private sealed class AnyServiceRouteBuilder(IServiceProvider inner) : IEndpointRouteBuilder
    {
        public IServiceProvider ServiceProvider { get; } = new AnyServiceProvider(inner);
        public ICollection<EndpointDataSource> DataSources { get; } = new List<EndpointDataSource>();
        public IApplicationBuilder CreateApplicationBuilder() => new ApplicationBuilder(ServiceProvider);
    }

    private sealed class AnyServiceProvider(IServiceProvider inner) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IServiceProviderIsService) ? new AnyServiceIsService() : inner.GetService(serviceType);
    }

    private sealed class AnyServiceIsService : IServiceProviderIsService
    {
        public bool IsService(Type serviceType) =>
            (serviceType.IsInterface || serviceType.IsClass) && serviceType != typeof(string) && !serviceType.IsArray;
    }
}
