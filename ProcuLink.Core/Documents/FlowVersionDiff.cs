namespace ProcuLink.Core.Documents;

/// <summary>One kind of change a flow version made. Names are value or table labels, output names, or standard ids for an added standard output.</summary>
public sealed record FlowVersionChange(string Section, string Action, IReadOnlyList<string> Names);

/// <summary>What a flow version changed from the one before, read from the two snapshots. Values, tables and columns match by key, outputs by id.</summary>
public static class FlowVersionDiff
{
    public static IReadOnlyList<FlowVersionChange> Between(FlowSnapshot? prev, FlowSnapshot cur)
    {
        if (prev is null) return [new("version", "first", [])];
        var changes = new List<FlowVersionChange>();
        void Add(string section, string action, IEnumerable<string> names)
        {
            var list = names.ToList();
            if (list.Count > 0) changes.Add(new(section, action, list));
        }

        var (oldFields, newFields) = (prev.Fields ?? FlowFieldList.Empty, cur.Fields ?? FlowFieldList.Empty);
        var oldTables = oldFields.Tables.ToDictionary(t => t.Key);
        var newTables = newFields.Tables.ToDictionary(t => t.Key);
        var shared = newTables.Keys.Where(oldTables.ContainsKey).ToHashSet();
        var before = Values(oldFields, shared);
        var after = Values(newFields, shared);
        var kept = after.Where(a => before.ContainsKey(a.Key)).Select(a => (Old: before[a.Key], New: a.Value)).ToList();
        Add("value", "added", after.Where(a => !before.ContainsKey(a.Key)).Select(a => a.Value.Label));
        Add("value", "removed", before.Where(b => !after.ContainsKey(b.Key)).Select(b => b.Value.Label));
        Add("value", "renamed", kept.Where(k => k.Old.Label != k.New.Label).Select(k => k.New.Label));
        Add("value", "meaning", kept.Where(k => k.Old.Meaning != k.New.Meaning).Select(k => k.New.Label));
        Add("value", "changed", kept.Where(k => k.Old.Type != k.New.Type || k.Old.Required != k.New.Required).Select(k => k.New.Label));
        Add("check", "added", kept.Where(k => k.Old.Check is null && k.New.Check is not null).Select(k => k.New.Label));
        Add("check", "removed", kept.Where(k => k.Old.Check is not null && k.New.Check is null).Select(k => k.New.Label));
        Add("check", "changed", kept.Where(k => k.Old.Check is not null && k.New.Check is not null
            && DocumentJson.Serialize(k.Old.Check) != DocumentJson.Serialize(k.New.Check)).Select(k => k.New.Label));
        Add("table", "added", newTables.Values.Where(t => !oldTables.ContainsKey(t.Key)).Select(t => t.Label));
        Add("table", "removed", oldTables.Values.Where(t => !newTables.ContainsKey(t.Key)).Select(t => t.Label));
        Add("table", "renamed", shared.Where(k => oldTables[k].Label != newTables[k].Label).Select(k => newTables[k].Label));

        var oldOutputs = (prev.Outputs ?? []).ToDictionary(o => o.Id);
        var newOutputs = cur.Outputs ?? [];
        var added = newOutputs.Where(o => !oldOutputs.ContainsKey(o.Id)).ToList();
        var same = newOutputs.Where(o => oldOutputs.ContainsKey(o.Id)).Select(o => (Old: oldOutputs[o.Id], New: o)).ToList();
        Add("standard", "added", added.Select(o => o.Standard).OfType<string>());
        Add("output", "added", added.Where(o => o.Standard is null).Select(o => o.Name));
        Add("output", "removed", oldOutputs.Values.Where(o => newOutputs.All(n => n.Id != o.Id)).Select(o => o.Name));
        Add("output", "renamed", same.Where(s => s.Old.Name != s.New.Name).Select(s => s.New.Name));
        Add("output", "standard", same.Where(s => s.Old.Standard != s.New.Standard).Select(s => s.New.Name));
        Add("output", "contents", same.Where(s => s.Old.Format != s.New.Format || s.Old.TemplateJson != s.New.TemplateJson
            || s.Old.TableKey != s.New.TableKey || s.Old.LayoutJson != s.New.LayoutJson
            || !(s.Old.Logo ?? []).AsSpan().SequenceEqual(s.New.Logo ?? [])).Select(s => s.New.Name));
        Add("output", "when", same.Where(s => s.Old.SendWhenJson != s.New.SendWhenJson).Select(s => s.New.Name));
        Add("output", "destination", same.Where(s => s.Old.DestinationId != s.New.DestinationId).Select(s => s.New.Name));
        return changes;
    }

    /// <summary>Header values by key, and the columns of tables both versions have, by table and column key.</summary>
    private static Dictionary<string, FlowField> Values(FlowFieldList list, IReadOnlySet<string> tables) =>
        list.Fields.Select(f => (Key: f.Key, Field: f))
            .Concat(list.Tables.Where(t => tables.Contains(t.Key)).SelectMany(t => t.Columns.Select(c => (Key: $"{t.Key}/{c.Key}", Field: c))))
            .GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First().Field);
}
