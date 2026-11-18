using System.Collections.Generic;
using System.Text.Json;
using Xunit;

namespace Synthigy.Tests
{
    public class SelectionTests
    {
        static string Wire(object? sel) => JsonSerializer.Serialize(Selection.Normalize(sel));

        [Fact]
        public void ScalarsAndTrueBecomeNull() =>
            Assert.Equal("{\"name\":null,\"email\":null}", Wire(new Selection { ["name"] = null, ["email"] = true }));

        [Fact]
        public void FieldsIsAFlatScalarList() =>
            Assert.Equal("{\"a\":null,\"b\":null}", Wire(Selection.Fields("a", "b")));

        [Fact]
        public void ATopLevelStringArrayIsFields() =>
            Assert.Equal("{\"a\":null}", Wire(new[] { "a" }));

        [Fact]
        public void ANestedSelectionIsARelation() =>
            Assert.Equal("{\"roles\":[{\"selections\":{\"name\":null}}]}", Wire(new Selection { ["roles"] = Selection.Fields("name") }));

        [Fact]
        public void ARelCarriesArgsAndAlias() =>
            Assert.Equal("{\"roles\":[{\"selections\":{\"name\":null},\"args\":{\"_limit\":5},\"alias\":\"top\"}]}",
                Wire(new Selection { ["roles"] = Selection.Rel(Selection.Fields("name"), new Args { ["_limit"] = 5 }, "top") }));

        [Fact]
        public void ARelWithoutArgsOrAliasOmitsThem() =>
            Assert.Equal("{\"roles\":[{\"selections\":{\"name\":null}}]}", Wire(new Selection { ["roles"] = Selection.Rel(Selection.Fields("name")) }));

        [Fact]
        public void SeveralRelsOnOneRelationStayInOrder() =>
            Assert.Equal("{\"roles\":[{\"selections\":{\"name\":null},\"alias\":\"a\"},{\"selections\":{\"name\":null},\"alias\":\"b\"}]}",
                Wire(new Selection { ["roles"] = new[] { Selection.Rel(Selection.Fields("name"), alias: "a"), Selection.Rel(Selection.Fields("name"), alias: "b") } }));

        [Fact]
        public void NoJoinIsInjectedAtAnyDepth()
        {
            var w = Wire(new Selection
            {
                ["roles"] = new Selection { ["name"] = null, ["scopes"] = Selection.Fields("name") },
                ["teams"] = Selection.Rel(Selection.Fields("name"), new Args { ["_maybe"] = new Dictionary<string, object?>() }),
                ["tags"] = new[] { "label" },
            });
            Assert.DoesNotContain("_join", w);
            Assert.Contains("\"scopes\":[{\"selections\":{\"name\":null}}]", w);
        }

        [Fact]
        public void AnExplicitJoinIsKept() =>
            Assert.Contains("\"_join\":\"inner\"", Wire(new Selection { ["roles"] = Selection.Rel(Selection.Fields("name"), new Args { ["_join"] = "inner" }) }));

        [Fact]
        public void AggregateEntriesPassThroughUnchanged()
        {
            var ops = new List<object?>
            {
                new Dictionary<string, object?> { ["alias"] = "votes", ["op"] = "count" },
                new Dictionary<string, object?> { ["alias"] = "rating", ["op"] = new Dictionary<string, object?> { ["avg"] = "value" } },
            };
            Assert.Equal("{\"title\":null,\"ratings\":[{\"alias\":\"votes\",\"op\":\"count\"},{\"alias\":\"rating\",\"op\":{\"avg\":\"value\"}}]}",
                Wire(new Selection { ["title"] = null, ["ratings"] = ops }));
        }

        [Fact]
        public void AggregatesMixWithRelsInOneList()
        {
            var w = Wire(new Selection
            {
                ["actors"] = new List<object?> { Selection.Rel(Selection.Fields("name"), alias: "cast"), new Dictionary<string, object?> { ["alias"] = "n", ["op"] = "count" } },
            });
            Assert.Equal("{\"actors\":[{\"selections\":{\"name\":null},\"alias\":\"cast\"},{\"alias\":\"n\",\"op\":\"count\"}]}", w);
        }

        [Fact]
        public void ARawRelationMapHasItsSelectionsNormalized() =>
            Assert.Equal("{\"roles\":[{\"selections\":{\"name\":null},\"args\":{\"_limit\":1}}]}",
                Wire(new Selection { ["roles"] = new Dictionary<string, object?> { ["selections"] = new[] { "name" }, ["args"] = new Dictionary<string, object?> { ["_limit"] = 1 } } }));

        [Fact]
        public void SliceCarriesTheSelectionWithoutJoin()
        {
            var op = Ops.Slice("movie", new Args { ["xid"] = Filter.Eq("m") }, Selection.Fields("actors"));
            Assert.Equal("{\"op\":\"slice\",\"entity\":\"movie\",\"args\":{\"xid\":{\"_eq\":\"m\"}},\"selections\":{\"actors\":null}}", JsonSerializer.Serialize(op));
        }

        [Fact]
        public void FilterBuildersHaveTheWireShape()
        {
            Assert.Equal("{\"_eq\":1}", JsonSerializer.Serialize(Filter.Eq(1)));
            Assert.Equal("{\"_neq\":1}", JsonSerializer.Serialize(Filter.Neq(1)));
            Assert.Equal("{\"_gt\":1}", JsonSerializer.Serialize(Filter.Gt(1)));
            Assert.Equal("{\"_ge\":1}", JsonSerializer.Serialize(Filter.Ge(1)));
            Assert.Equal("{\"_lt\":1}", JsonSerializer.Serialize(Filter.Lt(1)));
            Assert.Equal("{\"_le\":1}", JsonSerializer.Serialize(Filter.Le(1)));
            Assert.Equal("{\"_like\":\"a%\"}", JsonSerializer.Serialize(Filter.Like("a%")));
            Assert.Equal("{\"_ilike\":\"a%\"}", JsonSerializer.Serialize(Filter.ILike("a%")));
            Assert.Equal("{\"_is_null\":true}", JsonSerializer.Serialize(Filter.IsNull()));
            Assert.Equal("{\"_is_not_null\":true}", JsonSerializer.Serialize(Filter.IsNotNull()));
        }

        [Fact]
        public void InAndNinFlattenNestedLists()
        {
            Assert.Equal("{\"_in\":[1,2,3]}", JsonSerializer.Serialize(Filter.In(1, new[] { 2, 3 })));
            Assert.Equal("{\"_nin\":[\"a\",\"b\"]}", JsonSerializer.Serialize(Filter.Nin(new List<string> { "a", "b" })));
            Assert.Equal("{\"_in\":[\"abc\"]}", JsonSerializer.Serialize(Filter.In("abc")));
        }

        [Fact]
        public void LogicalCombinatorsNest() =>
            Assert.Equal("{\"_or\":[{\"a\":{\"_eq\":1}},{\"_not\":{\"b\":{\"_is_null\":true}}}]}",
                JsonSerializer.Serialize(Filter.Or(new Dictionary<string, object?> { ["a"] = Filter.Eq(1) }, Filter.Not(new Dictionary<string, object?> { ["b"] = Filter.IsNull() }))));

        [Fact]
        public void AndCombines() =>
            Assert.Equal("{\"_and\":[{\"a\":{\"_gt\":1}},{\"a\":{\"_lt\":9}}]}",
                JsonSerializer.Serialize(Filter.And(new Dictionary<string, object?> { ["a"] = Filter.Gt(1) }, new Dictionary<string, object?> { ["a"] = Filter.Lt(9) })));
    }
}
