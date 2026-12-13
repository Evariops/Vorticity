// The corpus and the schemas it is read against are the reference's at one version: spec/refresh.sh vendors the schemas
// of the version it pins, and every file of the corpus says the version that wrote it. A move of one without the other
// leaves files written by one version checked against the schemas of another.
//
// THE ORACLE IS THE REPOSITORY'S OWN FILES: the pin refresh.sh holds, and the versions the corpus manifest declares.
using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Vorticity.Conformance.Corpus;
using Vorticity.Conformance.Sidecar;
using Xunit;

namespace Vorticity.Conformance;

public sealed class CorpusPinTests
{
    private static readonly Regex PinnedRef = new Regex(@"^PINNED_REF=""([^""]+)""", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    [Fact]
    public void TheCorpusWasWrittenByTheVersionWhoseSchemasAreVendored()
    {
        string repository = Path.GetFullPath(Path.Combine(CorpusCatalog.Root, "..", ".."));
        Match pinned = PinnedRef.Match(System.IO.File.ReadAllText(Path.Combine(repository, "spec", "refresh.sh"), Encoding.UTF8));
        Assert.True(pinned.Success, "spec/refresh.sh holds no PINNED_REF.");
        string version = pinned.Groups[1].Value;

        JsonValue manifest = JsonParser.Parse(System.IO.File.ReadAllText(Path.Combine(CorpusCatalog.CorpusRoot, "manifest.json"), Encoding.UTF8));
        Assert.Equal(version, manifest.Require("generator").RequireString("vortex_version"));
        foreach (JsonValue file in manifest.Require("files").Items)
        {
            Assert.True(
                string.Equals(version, file.RequireString("vortex_version"), StringComparison.Ordinal),
                $"{file.RequireString("path")} was written by {file.RequireString("vortex_version")}; spec/ vendors {version}.");
        }
    }
}
