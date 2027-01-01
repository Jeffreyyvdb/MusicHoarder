using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.CleanEdits;
using MusicHoarder.Api.Tests.Invariants;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// Resolves what is registered and hands out an inert stand-in for everything else, so a handler's
/// service parameters bind without the services behind them. A handler that uses a stand-in throws.
/// </summary>
internal sealed class InertServices(IServiceProvider inner) : IServiceProvider
{
    public object? GetService(Type serviceType)
    {
        var real = inner.GetService(serviceType);
        if (real is not null) return real;
        if (serviceType.IsInterface)
            return DispatchProxy.Create(serviceType, typeof(ThrowingProxy));
        if (serviceType.IsClass && !serviceType.IsAbstract && serviceType != typeof(string))
            return RuntimeHelpers.GetUninitializedObject(serviceType);
        return null;
    }

    public class ThrowingProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException("Inert service used: the handler was reached.");
    }
}

/// <summary>What a request came to. <see cref="Threw"/> means a handler ran into an inert service.</summary>
internal sealed record RouteOutcome(int Status, bool Threw, JsonElement? Body)
{
    /// <summary>The two guards and the route's filters all let the request through to its handler.</summary>
    public bool Admitted => Threw || !Refused;

    public bool Refused => !Threw && (Status is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden || ErrorCode is not null);

    /// <summary>The <c>error</c> of a guard's or gate's JSON refusal.</summary>
    public string? Error => Text("error");

    /// <summary>The <c>errorCode</c> of a problem body.</summary>
    public string? ErrorCode => Text("errorCode");

    public string? Text(string property) =>
        Body is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public override string ToString() => Threw ? "handler" : $"{Status} {Error ?? ErrorCode}".TrimEnd();
}

/// <summary>
/// Sends one request the way production does past authentication: the demo's and the member's write
/// guards, then the real request delegate of the route the path resolves to, filters included. A
/// body is the handler's own request record, already bound.
/// </summary>
internal static class RouteHarness
{
    /// <param name="sessionId">The session the caller came in on, as authentication records it; none by default.</param>
    public static Task<RouteOutcome> SendAsync(
        CurrentUser caller, string method, string path, Action<IServiceCollection>? services = null, object? body = null,
        Guid? sessionId = null) =>
        RunAsync(caller, method, path, services, body, guards: true, endpoint: true, sessionId);

    /// <summary>The member's write guard alone: what <see cref="MemberWriteGuardMiddleware"/> says of this verb and path.</summary>
    public static Task<RouteOutcome> GuardAsync(CurrentUser caller, string method, string path) =>
        RunAsync(caller, method, path, null, null, guards: true, endpoint: false, sessionId: null);

    /// <summary>The route alone: its endpoint filters and handler, as if no guard stood before it.</summary>
    public static Task<RouteOutcome> EndpointAsync(
        CurrentUser caller, string method, string path, Action<IServiceCollection>? services = null) =>
        RunAsync(caller, method, path, services, null, guards: false, endpoint: true, sessionId: null);

    private static async Task<RouteOutcome> RunAsync(
        CurrentUser caller, string method, string path, Action<IServiceCollection>? configure, object? body,
        bool guards, bool endpoint, Guid? sessionId)
    {
        var pathOnly = path.Split('?')[0];
        var route = RouteTable.Resolve(method, pathOnly)
            ?? throw new InvalidOperationException($"No route answers {method} {path}.");

        var accessor = new TestCurrentUserAccessor(caller);
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUserAccessor>(accessor);
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddProblemDetails();
        services.AddSingleton<IHostApplicationLifetime>(new Lifetime(CancellationToken.None));
        configure?.Invoke(services);
        // The route table binds every class from the services, a request's body record included.
        if (body is not null)
            services.AddSingleton(body.GetType(), body);

        var http = new DefaultHttpContext { RequestServices = new InertServices(services.BuildServiceProvider()) };
        if (sessionId is { } session) http.Items[AuthenticationMiddleware.SessionIdItemKey] = session;
        http.Request.Method = method;
        http.Request.Path = pathOnly;
        if (path.Contains('?')) http.Request.QueryString = new QueryString(path[path.IndexOf('?')..]);
        new TemplateMatcher(TemplateParser.Parse(route.Endpoint.RoutePattern.RawText!.TrimStart('/')), new RouteValueDictionary())
            .TryMatch(pathOnly, http.Request.RouteValues);
        http.Response.Body = new AsyncOnlyBody();
        http.SetEndpoint(route.Endpoint);

        RequestDelegate handler = endpoint ? route.Endpoint.RequestDelegate! : _ => Task.CompletedTask;
        RequestDelegate pipeline = guards
            ? ctx => new DemoReadOnlyMiddleware(
                inner => new MemberWriteGuardMiddleware(handler).InvokeAsync(inner, accessor)).InvokeAsync(ctx, accessor)
            : handler;

        try
        {
            await pipeline(http);
        }
        catch (Exception ex) when (ReachedHandler(ex, route.Endpoint.Metadata.GetMetadata<MethodInfo>()))
        {
            return new RouteOutcome(http.Response.StatusCode, Threw: true, null);
        }

        var text = Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        JsonElement? answer = null;
        if (text.Length > 0 && text[0] is '{' or '[')
            answer = JsonDocument.Parse(text).RootElement.Clone();
        return new RouteOutcome(http.Response.StatusCode, Threw: false, answer);
    }

    private static bool ReachedHandler(Exception error, MethodInfo? handler)
    {
        if (handler is null)
            return false;

        var stateMachine = handler.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        return new StackTrace(error).GetFrames().Any(frame =>
        {
            var method = frame.GetMethod();
            return method == handler || (stateMachine is not null && method?.DeclaringType == stateMachine);
        });
    }

    /// <summary>Refuses a synchronous write, as Kestrel does.</summary>
    private sealed class AsyncOnlyBody : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw Refused();
        public override void Write(ReadOnlySpan<byte> buffer) => throw Refused();
        public override void WriteByte(byte value) => throw Refused();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            base.Write(buffer.ToArray(), 0, buffer.Length);
            return ValueTask.CompletedTask;
        }

        private static InvalidOperationException Refused() => new("Synchronous operations are disallowed.");
    }
}
