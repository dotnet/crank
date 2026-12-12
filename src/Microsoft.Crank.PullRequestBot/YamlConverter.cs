// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Yaml;

namespace Microsoft.Crank.PullRequestBot
{
    /// <summary>
    /// Converts YAML documents to JSON. Scalars are typed using the YAML 1.2 core schema
    /// such that booleans and numbers are not converted to strings.
    /// </summary>
    public static class YamlConverter
    {
        public static string ConvertToJson(string yaml)
        {
            using var document = YamlDocument.Parse(yaml);

            return ToJsonNode(document.RootElement)?.ToJsonString() ?? "null";
        }

        private static JsonNode ToJsonNode(YamlElement element)
        {
            switch (element.ValueKind)
            {
                case YamlValueKind.Object:
                    var obj = new JsonObject();
                    foreach (var property in element.EnumerateObject())
                    {
                        obj[property.Name] = ToJsonNode(property.Value);
                    }
                    return obj;

                case YamlValueKind.Array:
                    var array = new JsonArray();
                    foreach (var item in element.EnumerateArray())
                    {
                        array.Add(ToJsonNode(item));
                    }
                    return array;

                case YamlValueKind.Number:
                    if (element.TryGetInt64(out var l))
                    {
                        return JsonValue.Create(l);
                    }
                    else if (element.TryGetDecimal(out var m))
                    {
                        return JsonValue.Create(m);
                    }
                    else
                    {
                        var number = element.GetDouble();
                        return double.IsFinite(number) ? JsonValue.Create(number) : JsonValue.Create(number.ToString(CultureInfo.InvariantCulture));
                    }

                case YamlValueKind.True:
                    return JsonValue.Create(true);

                case YamlValueKind.False:
                    return JsonValue.Create(false);

                case YamlValueKind.Null:
                case YamlValueKind.Undefined:
                    return null;

                default:
                    return JsonValue.Create(element.GetString());
            }
        }
    }
}
