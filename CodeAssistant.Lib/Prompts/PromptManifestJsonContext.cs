using System.Text.Json.Serialization;

namespace CodeAssistant.Lib.Prompts
{
    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    internal partial class PromptManifestJsonContext : JsonSerializerContext
    {
    }
}