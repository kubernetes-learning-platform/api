using System.Text;
using Google.Protobuf;
using KubernetesLearning.Api.Errors;
using Microsoft.AspNetCore.Mvc.Formatters;

namespace KubernetesLearning.Api.Formatting;

public sealed class ProtoJsonInputFormatter : TextInputFormatter
{
    public ProtoJsonInputFormatter()
    {
        SupportedMediaTypes.Add("application/json");
        SupportedEncodings.Add(Encoding.UTF8);
    }

    protected override bool CanReadType(Type type) => ProtoJson.IsMessage(type);

    public override async Task<InputFormatterResult> ReadRequestBodyAsync(InputFormatterContext context, Encoding encoding)
    {
        using var reader = new StreamReader(context.HttpContext.Request.Body, encoding);
        var json = await reader.ReadToEndAsync(context.HttpContext.RequestAborted);

        object? message = null;
        var invalid = Attempt.Run<InvalidProtocolBufferException, InvalidJsonException>(
            () => message = ProtoJson.Parse(json, context.ModelType));
        if (invalid is null)
        {
            return await InputFormatterResult.SuccessAsync(message);
        }

        context.ModelState.TryAddModelError(context.ModelName, invalid.Message);
        return await InputFormatterResult.FailureAsync();
    }
}
