using BusinessOS.Application.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace BusinessOS.WebApi.Swagger;

// Documents the error envelope every endpoint can answer with (ExceptionHandlingMiddleware writes
// { statusCode, message, error }) so generated clients see typed errors, not just "200 OK".
// Only adds a status code the action did not already declare itself.
public class ErrorResponsesOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var anonymous = context.ApiDescription.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any();
        var method = context.ApiDescription.HttpMethod?.ToUpperInvariant();
        var mutates = method is "POST" or "PUT" or "PATCH" or "DELETE";
        var hasRouteParameter = context.ApiDescription.RelativePath?.Contains('{') == true;
        var schema = context.SchemaGenerator.GenerateSchema(typeof(ApiErrorDto), context.SchemaRepository);

        void Add(string code, string description)
        {
            if (operation.Responses.ContainsKey(code))
            {
                return;
            }

            operation.Responses[code] = new OpenApiResponse
            {
                Description = description,
                Content = { ["application/json"] = new OpenApiMediaType { Schema = schema } },
            };
        }

        Add("400", "Bad request (malformed input)");
        if (!anonymous)
        {
            Add("401", "Missing, invalid or expired access token");
            Add("403", "The role has no permission for this action, or the module is not in the plan");
        }

        if (hasRouteParameter)
        {
            Add("404", "The resource does not exist (or is not visible to the caller)");
        }

        if (mutates)
        {
            Add("409", "Conflict with the current state");
        }

        Add("422", "Validation failed, or a coded business rule rejected the request (message.code)");
        Add("500", "Unexpected server error");
    }
}
