using System.Text.Json;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Invocation;

/// <summary>
/// Tells, without running a tool, whether a call's arguments bind to the tool's parameters - the check
/// <see cref="InvalidArgumentsMiddleware"/> refuses on.
/// </summary>
public static class ToolArgumentConversion
{
    /// <summary>
    /// The arguments whose value the tool's own <see cref="AIFunction.JsonSerializerOptions"/> cannot convert to the type of
    /// its parameter in <see cref="AIFunction.UnderlyingMethod"/> - the conversion the tool attempts when it binds them, done
    /// without running the tool. Empty when every argument binds, and for a tool with no underlying method.
    /// </summary>
    /// <remarks>
    /// Parameters a caller never supplies from the arguments (a <see cref="CancellationToken"/>, an
    /// <see cref="IServiceProvider"/>, the <see cref="AIFunctionArguments"/> themselves), arguments the call leaves out and
    /// <see langword="null"/> values are not judged. A host that catches a <see cref="JsonException"/> from a tool can call
    /// this to tell a value that did not bind (the tool never ran) from an error the tool body threw.
    /// </remarks>
    /// <param name="function">The tool.</param>
    /// <param name="arguments">The call's arguments.</param>
    /// <returns>Each unconvertible argument's name and the parameter type it was meant for.</returns>
    public static IReadOnlyList<ToolArgumentMismatch> FindUnconvertible(AIFunction function, AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(arguments);
        var result = new List<ToolArgumentMismatch>();
        if (function.UnderlyingMethod is not { } method)
        {
            return result;
        }

        var options = function.JsonSerializerOptions;
        foreach (var parameter in method.GetParameters())
        {
            var type = parameter.ParameterType;
            if (parameter.Name is not { } name
                || type == typeof(CancellationToken)
                || type == typeof(IServiceProvider)
                || type == typeof(AIFunctionArguments)
                || !arguments.TryGetValue(name, out var value)
                || value is null
                || type.IsInstanceOfType(value)
                || (type == typeof(string) && value is JsonElement { ValueKind: JsonValueKind.String }))
            {
                continue;
            }

            if (!Converts(value, type, options))
            {
                result.Add(new ToolArgumentMismatch(name, SchemaType(function.JsonSchema, name) ?? TypeLabel(type)));
            }
        }

        return result;
    }

    private static bool Converts(object value, Type type, JsonSerializerOptions options)
    {
        try
        {
            var typeInfo = options.GetTypeInfo(type);
            var element = value is JsonElement json ? json : JsonSerializer.SerializeToElement(value, options.GetTypeInfo(value.GetType()));
            _ = element.Deserialize(typeInfo);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            // The options cannot describe this type: leave the judgement to the tool's own binding.
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    // The type the tool's schema declares for the parameter (what the model was shown), when it is a single word.
    private static string? SchemaType(JsonElement schema, string name) =>
        schema.ValueKind == JsonValueKind.Object
        && schema.TryGetProperty("properties", out var properties)
        && properties.ValueKind == JsonValueKind.Object
        && properties.TryGetProperty(name, out var property)
        && property.ValueKind == JsonValueKind.Object
        && property.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String
            ? type.GetString()
            : null;

    private static string TypeLabel(Type type) =>
        Nullable.GetUnderlyingType(type) is { } inner ? $"{inner.Name}?" : type.Name;

}

/// <summary>An argument whose value does not convert to its parameter's type.</summary>
/// <param name="Name">The parameter name.</param>
/// <param name="Type">The type the tool's schema declares for the parameter (<c>integer</c>, <c>boolean</c>), or the .NET type's short name when the schema does not give one word.</param>
public sealed record ToolArgumentMismatch(string Name, string Type);
