using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace CodeAssistant.Lib.Models
{
    /// <summary>Canonical JSON settings for <see cref="FeaturePlan"/>: camelCase, enums as strings, indented.</summary>
    public static class FeaturePlanJson
    {
        public static JsonSerializerOptions Options { get; } = CreateOptions(false);

        /// <summary>Same as <see cref="Options"/> but without the app-owned <c>costs</c> property.</summary>
        public static JsonSerializerOptions AgentOptions { get; } = CreateOptions(true);

        public static string Serialize(FeaturePlan plan)
        {
            return JsonSerializer.Serialize(plan, Options);
        }

        public static string SerializeForAgent(FeaturePlan plan)
        {
            return JsonSerializer.Serialize(plan, AgentOptions);
        }

        public static FeaturePlan Deserialize(string json)
        {
            return JsonSerializer.Deserialize<FeaturePlan>(json, Options) ?? throw new JsonException("Plan JSON is empty.");
        }

        private static JsonSerializerOptions CreateOptions(bool hideCosts)
        {
            JsonSerializerOptions options = new(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
            };
            options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            if (hideCosts)
            {
                options.TypeInfoResolver = new DefaultJsonTypeInfoResolver
                {
                    Modifiers =
                    {
                        typeInfo =>
                        {
                            if (typeInfo.Type == typeof(FeaturePlan))
                            {
                                typeInfo.Properties.Remove(typeInfo.Properties.First(p => p.Name == "costs"));
                            }
                        },
                    },
                };
            }

            options.MakeReadOnly(populateMissingResolver: true);
            return options;
        }
    }
}
