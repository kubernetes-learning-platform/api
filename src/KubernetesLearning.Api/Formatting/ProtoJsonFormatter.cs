using System.Text;
using Google.Protobuf;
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

        try
        {
            return await InputFormatterResult.SuccessAsync(ProtoJson.Parse(json, context.ModelType));
        }
        catch (Exception exception) when (exception is InvalidProtocolBufferException or InvalidJsonException)
        {
            context.ModelState.TryAddModelError(context.ModelName, exception.Message);
            return await InputFormatterResult.FailureAsync();
        }
    }
}

public sealed class ProtoJsonOutputFormatter : TextOutputFormatter
{
    public ProtoJsonOutputFormatter()
    {
        SupportedMediaTypes.Add("application/json");
        SupportedEncodings.Add(Encoding.UTF8);
    }

    protected override bool CanWriteType(Type? type) => type is not null && ProtoJson.IsMessage(type);

    public override Task WriteResponseBodyAsync(OutputFormatterWriteContext context, Encoding selectedEncoding) =>
        context.HttpContext.Response.WriteAsync(ProtoJson.Format((IMessage)context.Object!), selectedEncoding);
}
