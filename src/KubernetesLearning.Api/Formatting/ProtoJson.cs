using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace KubernetesLearning.Api.Formatting;

public static class ProtoJson
{
    private static readonly JsonFormatter formatter = new(JsonFormatter.Settings.Default);
    private static readonly JsonParser parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    public static string Format(IMessage message) => formatter.Format(message);

    public static IMessage Parse(string json, Type messageType) => parser.Parse(json, DescriptorOf(messageType));

    public static bool IsMessage(Type type) => typeof(IMessage).IsAssignableFrom(type);

    private static MessageDescriptor DescriptorOf(Type messageType) =>
        messageType.GetProperty("Descriptor", typeof(MessageDescriptor))?.GetValue(null) as MessageDescriptor
        ?? throw new ArgumentException($"{messageType} is not a generated Protobuf message.", nameof(messageType));
}
