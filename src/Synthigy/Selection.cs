using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace Synthigy
{
    /// <summary>Fields and relations a read returns: a field maps to null, a relation to a nested Selection or a Rel.</summary>
    public sealed class Selection : Dictionary<string, object?>
    {
        public static Selection Fields(params string[] names)
        {
            var s = new Selection();
            foreach (var n in names) s[n] = null;
            return s;
        }

        /// <summary>A relation selection with filter args and an output alias.</summary>
        public static RelationConfig Rel(Selection selections, Args? args = null, string? alias = null) =>
            new RelationConfig { Selections = selections, Args = args, Alias = alias };

        internal static object? Normalize(object? sel) => sel switch
        {
            null => null,
            bool => null,
            string[] fields => fields.ToDictionary(f => f, f => (object?)null),
            RelationConfig c => c.ToWire(),
            IEnumerable<RelationConfig> cs => cs.Select(c => (object?)c.ToWire()).ToList(),
            IDictionary<string, object?> m => NormalizeMap(m),
            _ => sel,
        };

        static Dictionary<string, object?> NormalizeMap(IDictionary<string, object?> m)
        {
            var out_ = new Dictionary<string, object?>(m.Count);
            foreach (var kv in m) out_[kv.Key] = NormalizeValue(kv.Value);
            return out_;
        }

        static object? NormalizeValue(object? v)
        {
            switch (v)
            {
                case null:
                case bool:
                    return null;
                case string[] fields:
                    return Wrap(Normalize(fields));
                case RelationConfig c:
                    return new List<object?> { c.ToWire() };
                case IEnumerable<RelationConfig> cs:
                    return cs.Select(c => (object?)c.ToWire()).ToList();
                case IDictionary<string, object?> m:
                    return m.ContainsKey("selections")
                        ? new List<object?> { RelMapToWire(m) }
                        : Wrap(NormalizeMap(m));
                case string:
                    return v;
                case IEnumerable items:
                    var list = items.Cast<object?>().ToList();
                    if (list.Count > 0 && list[0] is string)
                        return Wrap(Normalize(list.OfType<string>().ToArray()));
                    return list.Select(it => it switch
                    {
                        RelationConfig c => c.ToWire(),
                        IDictionary<string, object?> m when m.ContainsKey("selections") => RelMapToWire(m),
                        _ => it,
                    }).ToList();
                default:
                    return v;
            }
        }

        static List<object?> Wrap(object? selections) =>
            new List<object?> { new Dictionary<string, object?> { ["selections"] = selections } };

        static Dictionary<string, object?> RelMapToWire(IDictionary<string, object?> m)
        {
            var out_ = new Dictionary<string, object?>(m);
            out_["selections"] = Normalize(m["selections"]);
            return out_;
        }
    }

    /// <summary>Read arguments: field conditions plus _and, _or, _not, _limit, _offset, _order_by, _distinct, _join.</summary>
    public sealed class Args : Dictionary<string, object?>
    {
    }

    /// <summary>A relation selection with optional args and alias; build one with Selection.Rel.</summary>
    public sealed class RelationConfig
    {
        public object? Selections { get; set; }
        public Args? Args { get; set; }
        public string? Alias { get; set; }

        internal Dictionary<string, object?> ToWire()
        {
            var m = new Dictionary<string, object?> { ["selections"] = Selection.Normalize(Selections) };
            if (Args != null && Args.Count > 0) m["args"] = Args;
            if (!string.IsNullOrEmpty(Alias)) m["alias"] = Alias;
            return m;
        }
    }

    /// <summary>Field conditions and logical combinators for Args.</summary>
    public static class Filter
    {
        public static Dictionary<string, object?> Eq(object? v) => Cond("_eq", v);
        public static Dictionary<string, object?> Neq(object? v) => Cond("_neq", v);
        public static Dictionary<string, object?> Gt(object? v) => Cond("_gt", v);
        public static Dictionary<string, object?> Ge(object? v) => Cond("_ge", v);
        public static Dictionary<string, object?> Lt(object? v) => Cond("_lt", v);
        public static Dictionary<string, object?> Le(object? v) => Cond("_le", v);
        public static Dictionary<string, object?> In(params object?[] vals) => Cond("_in", Flatten(vals));
        public static Dictionary<string, object?> Nin(params object?[] vals) => Cond("_nin", Flatten(vals));
        public static Dictionary<string, object?> Like(string pattern) => Cond("_like", pattern);
        public static Dictionary<string, object?> ILike(string pattern) => Cond("_ilike", pattern);
        public static Dictionary<string, object?> IsNull() => Cond("_is_null", true);
        public static Dictionary<string, object?> IsNotNull() => Cond("_is_not_null", true);
        public static Dictionary<string, object?> And(params IDictionary<string, object?>[] clauses) => Cond("_and", clauses.ToList());
        public static Dictionary<string, object?> Or(params IDictionary<string, object?>[] clauses) => Cond("_or", clauses.ToList());
        public static Dictionary<string, object?> Not(IDictionary<string, object?> clause) => Cond("_not", clause);

        static Dictionary<string, object?> Cond(string op, object? v) => new Dictionary<string, object?> { [op] = v };

        static List<object?> Flatten(object?[] vals)
        {
            var out_ = new List<object?>();
            foreach (var v in vals)
            {
                if (v is IEnumerable e && v is not string) out_.AddRange(e.Cast<object?>());
                else out_.Add(v);
            }
            return out_;
        }
    }
}
