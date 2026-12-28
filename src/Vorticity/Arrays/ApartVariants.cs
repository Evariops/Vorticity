namespace Vorticity.Arrays;

/// <summary>What a scan's reader reads of a shredded variant column handed back as its shredding holds it (<see cref="ScanContext.VariantsApart"/>).</summary>
internal enum ApartVariants : byte
{
    /// <summary>Nothing: its rows are put back together.</summary>
    None,

    /// <summary>Its typed columns, whole: a job that writes them again, or counts them beside what it writes.</summary>
    Values,

    /// <summary>Which rows its typed columns hold a value in alone: a census of its paths (<see cref="Types.Variants.ApartCensus"/>).</summary>
    Presence,
}
