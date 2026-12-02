namespace SHARD.ViewModels;

/// <summary>A table the selected WAL frames' records fit, offered in the WAL tab's "Add records"
/// list. <paramref name="TypeMismatches"/> counts the records' values of a type the table's
/// columns wouldn't hold: allowed, but a sign it may be the wrong table.</summary>
public sealed record AssignableTableViewModel(string Name, int TypeMismatches)
{
    public string Label => TypeMismatches == 0
        ? Name
        : $"{Name}  ({TypeMismatches} value{(TypeMismatches == 1 ? "" : "s")} of unexpected type)";

    public override string ToString() => Label;
}
