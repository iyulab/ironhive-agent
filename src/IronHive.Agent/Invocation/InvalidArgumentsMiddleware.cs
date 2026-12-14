using System.Text.Json;
using IronHive.Agent.Mode;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IronHive.Agent.Invocation;

/// <summary>
/// Refuses a call whose arguments cannot run the tool, before anything else judges it: arguments that could not be parsed
/// from the model's response (<see cref="FunctionCallContent.Exception"/> is set), arguments that leave out a parameter
/// the tool's schema marks required, or a value that does not convert to its parameter's type (<c>"ten"</c> for an
/// <see cref="int"/>). The type check is the tool's own conversion - its <see cref="AIFunction.JsonSerializerOptions"/>
/// over the parameter types of <see cref="AIFunction.UnderlyingMethod"/> - so whatever the tool would accept still runs
/// (<c>"10"</c> for an <see cref="int"/> under the default options); a tool with no underlying method is not type-checked.
/// A tool never runs on partial, empty or unconvertible arguments, and the model receives a
/// <see cref="ToolCallRefusal"/> (<see cref="ToolCallRefusalKind.InvalidArguments"/>) naming what is wrong so it can
/// re-issue the call. Turned off by <see cref="ToolInvocationOptions.RefuseInvalidArguments"/>.
/// </summary>
/// <remarks>
/// It belongs first in a pipeline, ahead of the permission gate: a permission rule cannot judge a call that does not say
/// what it targets (a write without a path), so such a call would otherwise reach the gate as «ask the operator» and, with
/// nobody to ask, come back to the model as an approval refusal instead of «path is required».
/// </remarks>
public sealed partial class InvalidArgumentsMiddleware : IToolInvocationMiddleware
{
    private readonly ToolInvocationOptions _options;
    private readonly ILogger _logger;

    /// <summary>Creates the middleware.</summary>
    /// <param name="options">Whether it refuses; defaults when null.</param>
    /// <param name="logger">Receives a line per refused call; optional.</param>
    public InvalidArgumentsMiddleware(ToolInvocationOptions? options = null, ILogger<InvalidArgumentsMiddleware>? logger = null)
    {
        _options = options ?? new ToolInvocationOptions();
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public ValueTask<object?> InvokeAsync(FunctionInvocationContext context, ToolInvocationNext next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        // A tool the request did not offer has no parameters to check: it answers «not found» whatever the arguments.
        if (!_options.RefuseInvalidArguments || context.Function is UnknownToolFunction)
        {
            return next(context, cancellationToken);
        }

        if (context.CallContent?.Exception is { } parseError)
        {
            LogUnparseable(_logger, context.Function.Name, parseError.GetType().Name);
            return new ValueTask<object?>(new ToolCallRefusal(
                ToolCallRefusalKind.InvalidArguments,
                $"its arguments could not be parsed ({parseError.GetType().Name}: {parseError.Message}). Re-issue the call with complete arguments that are valid JSON matching the tool's schema."));
        }

        var missing = MissingRequired(context.Function.JsonSchema, context.Arguments);
        if (missing.Count > 0)
        {
            LogMissing(_logger, context.Function.Name, missing.Count);
            var names = string.Join(", ", missing.Select(n => $"'{n}'"));
            return new ValueTask<object?>(new ToolCallRefusal(
                ToolCallRefusalKind.InvalidArguments,
                $"{context.Function.Name} needs {names}, which the call did not include. Re-issue the call with every required argument."));
        }

        var unconvertible = Unconvertible(context.Function, context.Arguments);
        if (unconvertible.Count > 0)
        {
            LogUnconvertible(_logger, context.Function.Name, unconvertible.Count);
            var names = string.Join(", ", unconvertible.Select(n => $"'{n.Name}' ({n.Type})"));
            return new ValueTask<object?>(new ToolCallRefusal(
                ToolCallRefusalKind.InvalidArguments,
                $"{context.Function.Name} cannot take the value given for {names}. Re-issue the call with values of the types the tool's schema declares."));
        }

        return next(context, cancellationToken);
    }

    // The arguments whose value the tool's own serializer options cannot convert to the parameter's type - the conversion
    // the tool would attempt when it binds them. Parameters the caller does not supply from the arguments (cancellation
    // token, service provider, the arguments object itself) and values already of the parameter's type are skipped.
    private static List<(string Name, string Type)> Unconvertible(AIFunction function, AIFunctionArguments arguments)
    {
        var result = new List<(string, string)>();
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
                || type.IsInstanceOfType(value))
            {
                continue;
            }

            if (!Converts(value, type, options))
            {
                result.Add((name, TypeLabel(type)));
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

    private static string TypeLabel(Type type) =>
        Nullable.GetUnderlyingType(type) is { } inner ? $"{inner.Name}?" : type.Name;

    // The schema's «required» names that the call's arguments leave out. The arguments dictionary's own comparer decides a
    // match, which is how the tool's parameters are bound when it runs.
    private static List<string> MissingRequired(JsonElement schema, AIFunctionArguments arguments)
    {
        var missing = new List<string>();
        if (schema.ValueKind != JsonValueKind.Object
            || !schema.TryGetProperty("required", out var required)
            || required.ValueKind != JsonValueKind.Array)
        {
            return missing;
        }

        foreach (var name in required.EnumerateArray())
        {
            if (name.ValueKind == JsonValueKind.String && name.GetString() is { } parameter && !arguments.ContainsKey(parameter))
            {
                missing.Add(parameter);
            }
        }

        return missing;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool {Tool} not run: its arguments could not be parsed ({ErrorType})")]
    private static partial void LogUnparseable(ILogger logger, string tool, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool {Tool} not run: {Count} argument(s) do not convert to the parameter type")]
    private static partial void LogUnconvertible(ILogger logger, string tool, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool {Tool} not run: {Count} required argument(s) missing")]
    private static partial void LogMissing(ILogger logger, string tool, int count);
}
