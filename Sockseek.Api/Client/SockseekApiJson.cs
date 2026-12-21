using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sockseek.Api;

public static class SockseekApiJson
{
    public static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        ConfigureSerializerOptions(options);
        return options;
    }

    public static void ConfigureSerializerOptions(JsonSerializerOptions options)
    {
        // A client may write an object's kind after its other fields.
        options.AllowOutOfOrderMetadataProperties = true;
        if (!options.TypeInfoResolverChain.Contains(SockseekApiJsonContext.Default))
            options.TypeInfoResolverChain.Insert(0, SockseekApiJsonContext.Default);
    }
}
