using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace KubernetesLearning.Api.Formatting;

/// <summary>
/// The proto3 JSON mapping used for every REST body: lowerCamelCase field names, enums as their names,
/// default values left out. Unknown fields are ignored on read, so a newer client still works.
/// </summary>
public static class ProtoJson
{
    private static readonly JsonFormatter _formatter = new(JsonFormatter.Settings.Default);
    private static readonly JsonParser _parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    /// <summary>Writes a message as proto3 JSON.</summary>
    public static string Format(IMessage message) => _formatter.Format(message);

    /// <summary>Reads proto3 JSON into a message of the given type.</summary>
    /// <exception cref="InvalidProtocolBufferException">The JSON doesn't match the message.</exception>
    /// <exception cref="InvalidJsonException">The text isn't valid JSON.</exception>
    public static IMessage Parse(string json, Type messageType) => _parser.Parse(json, DescriptorOf(messageType));

    /// <summary>Whether a type is a generated Protobuf message.</summary>
    public static bool IsMessage(Type type) => typeof(IMessage).IsAssignableFrom(type);

    private static MessageDescriptor DescriptorOf(Type messageType) =>
        messageType.GetProperty("Descriptor", typeof(MessageDescriptor))?.GetValue(null) as MessageDescriptor
        ?? throw new ArgumentException($"{messageType} is not a generated Protobuf message.", nameof(messageType));
}
