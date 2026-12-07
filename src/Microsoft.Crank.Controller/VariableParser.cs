// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McMaster.Extensions.CommandLineUtils.Abstractions;

namespace Microsoft.Crank.Controller
{
    public class VariableParser : IValueParser
    {
        private static readonly JsonDocumentOptions JsonParseOptions = new()
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        };

        public Type TargetType { get; } = typeof(ValueTuple<string, JsonNode>);

        public object Parse(string argName, string value, CultureInfo culture)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return default(ValueTuple<string, JsonNode>);
            }

            var fragments = value!.Split('=', 2);

            var variableKey = fragments[0].Trim();
            
            try
            {
                // variable value, a json format value, such as json object, array, number, etc.
                var variableValue = JsonNode.Parse(NormalizeQuotes(fragments[1].Trim()), documentOptions: JsonParseOptions);

                return (variableKey, variableValue);
            }
            catch (Exception ex)
            {
                throw new FormatException(
                $"Invalid {argName} argument: '{variableKey}' is not a valid JSON value.",
                ex);
            }
        }

        private static string NormalizeQuotes(string json)
        {
            var result = new StringBuilder(json.Length);
            var quote = '\0';

            for (var i = 0; i < json.Length; i++)
            {
                var character = json[i];

                if (quote == '\0')
                {
                    if (character is '\'' or '"')
                    {
                        quote = character;
                        result.Append('"');
                    }
                    else if (character == '/' && i + 1 < json.Length && json[i + 1] is '/' or '*')
                    {
                        // Preserve comments so apostrophes inside them are not treated as quotes.
                        var end = json[i + 1] == '/'
                            ? json.IndexOfAny(['\r', '\n'], i + 2)
                            : json.IndexOf("*/", i + 2, StringComparison.Ordinal);
                        var length = end < 0 ? json.Length - i : end - i + (json[i + 1] == '*' ? 2 : 0);
                        result.Append(json, i, length);
                        i += length - 1;
                    }
                    else
                    {
                        result.Append(character);
                    }
                }
                else if (character == '\\' && i + 1 < json.Length)
                {
                    var escaped = json[++i];
                    if (quote == '\'' && escaped == '\'')
                    {
                        result.Append('\'');
                    }
                    else
                    {
                        result.Append('\\').Append(escaped);
                    }
                }
                else if (character == quote)
                {
                    result.Append('"');
                    quote = '\0';
                }
                else if (quote == '\'' && character == '"')
                {
                    result.Append("\\\"");
                }
                else
                {
                    result.Append(character);
                }
            }

            if (quote != '\0')
            {
                throw new JsonException("Unterminated quoted string.");
            }

            return result.ToString();
        }
    }
}
