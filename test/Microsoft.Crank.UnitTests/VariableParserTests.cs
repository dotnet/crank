// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Crank.Controller;
using Xunit;

namespace Microsoft.Crank.UnitTests
{
    public class VariableParserTests
    {
        [Theory]
        [InlineData("""['accept-encoding:deflate','x-header:demo']""", """["accept-encoding:deflate","x-header:demo"]""")]
        [InlineData("""{'name':'value','nested':[true,42,null]}""", """{"name":"value","nested":[true,42,null]}""")]
        [InlineData("""'it\'s "quoted"'""", """" "it's \"quoted\"" """")]
        [InlineData("""{"name":"it's \"quoted\""}""", """{"name":"it's \"quoted\""}""")]
        [InlineData("""'C:\\temp\\file\u0020name\n'""", """" "C:\\temp\\file name\n" """")]
        [InlineData("/* don't replace ' */ ['value',] // it's a comment", """["value"]""")]
        [InlineData("// don't replace '\n['value']", """["value"]""")]
        public void ParsesLegacyQuotesWithoutChangingValues(string input, string expected)
        {
            var parser = new VariableParser();

            var (key, value) = ((string, JsonNode))parser.Parse(
                "variable-json", "test=" + input, CultureInfo.InvariantCulture);

            Assert.Equal("test", key);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), value));
        }

        [Theory]
        [InlineData("['unterminated]")]
        [InlineData("""{'name':'invalid\q'}""")]
        [InlineData("""['value' 'missing comma']""")]
        public void RejectsMalformedValues(string input)
        {
            var exception = Assert.Throws<FormatException>(() =>
                new VariableParser().Parse("variable-json", "test=" + input, CultureInfo.InvariantCulture));

            Assert.Contains("'test' is not a valid JSON value", exception.Message);
        }
    }
}
