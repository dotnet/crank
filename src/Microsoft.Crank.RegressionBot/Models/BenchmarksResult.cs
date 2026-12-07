// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Text.Json.Nodes;

namespace Microsoft.Crank.RegressionBot.Models
{
    public class BenchmarksResult
    {
        public int Id { get; set; }
        public bool Excluded { get; set; }
        public DateTimeOffset DateTimeUtc { get; set; }
        public string Session { get; set; }
        public string Scenario { get; set; }
        public string Description { get; set; }
        public string Document { get; set; }

        [MessagePack.IgnoreMember]
        private JsonObject _data;

        [MessagePack.IgnoreMember]
        [System.Text.Json.Serialization.JsonIgnore]
        public JsonObject Data => _data ??= JsonNode.Parse(Document, documentOptions: new System.Text.Json.JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = System.Text.Json.JsonCommentHandling.Skip
        }).AsObject();
    }
}
