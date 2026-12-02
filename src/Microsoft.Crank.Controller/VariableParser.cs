// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Globalization;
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
                var variableValue = JsonNode.Parse(fragments[1].Trim(), documentOptions: JsonParseOptions);

                return (variableKey, variableValue);
            }
            catch (Exception ex)
            {
                throw new FormatException(
                $"Invalid {argName} argument: '{variableKey}' is not a valid JSON value.",
                ex);
            }
        }
    }
}
