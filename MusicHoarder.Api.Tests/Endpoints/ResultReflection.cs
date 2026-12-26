using System.Reflection;
using Microsoft.AspNetCore.Http;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>Reads an endpoint result and its anonymous body by property name.</summary>
internal static class ResultReflection
{
    public static object Value(IResult result)
        => result.GetType().GetProperty("Value")!.GetValue(result)!;

    public static T GetProperty<T>(object obj, string name)
    {
        var prop = obj.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new InvalidOperationException($"Property '{name}' not found on {obj.GetType()}");
        return (T)prop.GetValue(obj)!;
    }
}
