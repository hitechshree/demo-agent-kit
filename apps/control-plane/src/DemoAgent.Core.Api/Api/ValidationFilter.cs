using DemoAgent.Shared.Http;
using System.Text.Json;
using FluentValidation;

namespace DemoAgent.Core.Api.Api;

/// <summary>Runs the FluentValidation validator of the request body <typeparamref name="T"/>; 400 on failure.</summary>
public sealed class ValidationFilter<T> : IEndpointFilter
    where T : class
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var body = context.Arguments.OfType<T>().FirstOrDefault();
        if (body is null)
        {
            throw new ApiException(ErrorCodes.ValidationFailed, 400, "Validation failed", "A request body is required.");
        }

        var validator = context.HttpContext.RequestServices.GetRequiredService<IValidator<T>>();
        var result = await validator.ValidateAsync(body, context.HttpContext.RequestAborted).ConfigureAwait(false);
        if (result.IsValid)
        {
            return await next(context).ConfigureAwait(false);
        }

        var errors = result.Errors
            .GroupBy(e => SnakeCasePath(e.PropertyName))
            .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray());
        throw new ApiException(ErrorCodes.ValidationFailed, 400, "Validation failed", null, errors);
    }

    /// <summary><c>Visitor.Email</c> -> <c>visitor.email</c>, matching the snake_case JSON body.</summary>
    internal static string SnakeCasePath(string propertyName) =>
        string.Join('.', propertyName.Split('.').Select(part =>
        {
            var bracket = part.IndexOf('[', StringComparison.Ordinal);
            return bracket < 0
                ? JsonNamingPolicy.SnakeCaseLower.ConvertName(part)
                : JsonNamingPolicy.SnakeCaseLower.ConvertName(part[..bracket]) + part[bracket..];
        }));
}
