using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

namespace Synthigy.Tests
{
    public class ComposeTests
    {
        static List<JsonObject> Rows(string json) => JsonNode.Parse(json)!.AsArray().Select(n => (JsonObject)n!.DeepClone()).ToList();

        [Fact]
        public void ATreeNestsChildrenUnderTheRoot()
        {
            var t = Tree.Compose(Rows("[{\"xid\":\"r\"},{\"xid\":\"a\",\"parent\":{\"xid\":\"r\"}},{\"xid\":\"b\",\"parent\":{\"xid\":\"r\"}},{\"xid\":\"c\",\"parent\":{\"xid\":\"a\"}}]"), "parent", "r")!;
            Assert.Equal(new[] { "a", "b" }, t["_children"]!.AsArray().Select(c => c!["xid"]!.GetValue<string>()));
            Assert.Equal("c", t["_children"]![0]!["_children"]![0]!["xid"]!.GetValue<string>());
            Assert.Empty(t["_children"]![1]!["_children"]!.AsArray());
        }

        [Fact]
        public void AMissingRootIsNull() =>
            Assert.Null(Tree.Compose(Rows("[{\"xid\":\"a\"}]"), "parent", "nope"));

        [Fact]
        public void NoRowsIsNullAndAnEmptyForest()
        {
            Assert.Null(Tree.Compose(new List<JsonObject>(), "parent"));
            Assert.Empty(Tree.ComposeForest(new List<JsonObject>(), "parent"));
        }

        [Fact]
        public void TheFirstRowIsTheRootByDefault() =>
            Assert.Equal("r", Tree.Compose(Rows("[{\"xid\":\"r\"},{\"xid\":\"a\",\"parent\":\"r\"}]"), "parent")!["xid"]!.GetValue<string>());

        [Fact]
        public void AForestRootsEveryRowWhoseParentIsMissing()
        {
            var f = Tree.ComposeForest(Rows("[{\"xid\":\"a\",\"parent\":{\"xid\":\"gone\"}},{\"xid\":\"b\"},{\"xid\":\"c\",\"parent\":{\"xid\":\"a\"}},{\"xid\":\"s\",\"parent\":{\"xid\":\"s\"}}]"), "parent");
            Assert.Equal(new[] { "a", "b", "s" }, f.Select(t => t["xid"]!.GetValue<string>()));
            Assert.Equal("c", f[0]["_children"]![0]!["xid"]!.GetValue<string>());
        }

        [Fact]
        public void ACycleDoesNotLoop()
        {
            var t = Tree.Compose(Rows("[{\"xid\":\"a\",\"parent\":{\"xid\":\"b\"}},{\"xid\":\"b\",\"parent\":{\"xid\":\"a\"}}]"), "parent", "a")!;
            Assert.Equal("b", t["_children"]![0]!["xid"]!.GetValue<string>());
            Assert.Empty(t["_children"]![0]!["_children"]!.AsArray());
        }

        [Fact]
        public void TheChildrenKeyIsConfigurable() =>
            Assert.True(Tree.Compose(Rows("[{\"xid\":\"r\"}]"), "parent", "r", "kids")!.ContainsKey("kids"));

        [Fact]
        public void TheParentIsFoundInEitherCasing()
        {
            Assert.Single(Tree.Compose(Rows("[{\"xid\":\"r\"},{\"xid\":\"a\",\"parent_node\":{\"xid\":\"r\"}}]"), "parent-node", "r")!["_children"]!.AsArray());
            Assert.Single(Tree.Compose(Rows("[{\"xid\":\"r\"},{\"xid\":\"a\",\"parent-node\":\"r\"}]"), "parent_node", "r")!["_children"]!.AsArray());
        }

        [Fact]
        public void EuuidAndEidAlsoIdentifyRows() =>
            Assert.Single(Tree.Compose(Rows("[{\"euuid\":\"r\"},{\"_eid\":\"a\",\"parent\":{\"euuid\":\"r\"}}]"), "parent", "r")!["_children"]!.AsArray());

        [Fact]
        public void ComposingLeavesTheInputRowsAlone()
        {
            var rows = Rows("[{\"xid\":\"r\"},{\"xid\":\"a\",\"parent\":{\"xid\":\"r\"}}]");
            Tree.Compose(rows, "parent", "r");
            Assert.False(rows[0].ContainsKey("_children"));
        }
    }
}
