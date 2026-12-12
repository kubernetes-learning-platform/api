using System.Text;
using Google.Protobuf;
using Microsoft.AspNetCore.Mvc.Formatters;

namespace KubernetesLearning.Api.Formatting;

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
