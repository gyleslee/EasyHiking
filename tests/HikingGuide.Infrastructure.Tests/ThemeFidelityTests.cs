using System.Text.Json;
using System.Text;
using System.IO.Compression;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Maps.Themes;

namespace HikingGuide.Infrastructure.Tests;

public sealed class ThemeFidelityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveAsCopiesResourcesAndAppearanceWithoutOriginalPackage(bool copyCurrentEdits)
    {
        var folder = Directory.CreateTempSubdirectory("theme-independent-copy-");
        try
        {
            string path = Path.Combine(folder.FullName, "original.xml");
            string icon = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><path d="M2 20L12 4L22 20Z"/></svg>""";
            File.WriteAllText(Path.Combine(folder.FullName, "peak.svg"), icon);
            File.WriteAllText(path, """
                <rendertheme version="5">
                  <rule e="node" k="natural" v="peak">
                    <symbol src="file:peak.svg"/>
                    <caption k="name" fill="#224466" font-size="12"/>
                  </rule>
                </rendertheme>
                """);
            var registry = new ThemeRegistry(folder.FullName);
            var original = registry.Import(path).Single();
            ThemeEditDocument? edit = null;
            string color = "#224466";
            if (copyCurrentEdits)
            {
                edit = ThemeEditDocument.Copy(original, "pending");
                color = "#123456";
                edit.UpdateAttribute(ThemeEditDocument.NodeId(edit.Root.Descendants("caption").Single()), "fill", color);
                using var custom = new MemoryStream(Encoding.UTF8.GetBytes(icon.Replace("L12 4", "L12 8", StringComparison.Ordinal)));
                string src = edit.AddResource("personal.svg", custom);
                edit.UpdateAttribute(ThemeEditDocument.NodeId(edit.Root.Descendants("symbol").Single()), "src", src);
            }
            var copy = registry.CreateIndependentCopy(original, edit, "independent");
            Assert.NotEqual(original.Id, copy.Source.Id);
            Assert.Equal(ThemePackage.EmptyHash, copy.Source.SourceHash);
            Assert.Empty(copy.Source.SourceThemeId);
            Assert.Single(copy.Source.Resources);
            Assert.False(copy.CanUndo);
            registry.SavePersonal(copy);
            registry.Remove(original.Id);
            Assert.False(File.Exists(Path.Combine(folder.FullName, "VectorThemes", original.PackageHash + ".zip")));
            registry = new ThemeRegistry(folder.FullName);
            var reopened = registry.OpenPersonal(copy.Source.Id);
            Assert.Equal(color, (string?)reopened.Root.Descendants("caption").Single().Attribute("fill"));
            Assert.Single(registry.Preview(reopened, "").Images);
            reopened.UpdateAttribute(ThemeEditDocument.NodeId(reopened.Root.Descendants("caption").Single()), "fill", "#FFFFFF");
            var baseline = registry.PreviewComparison(reopened, "", null);
            Assert.Contains(baseline.Layers, layer => Equals(layer.Paint.GetValueOrDefault("text-color"), color));
            Assert.Single(baseline.Images);
            string exported = Path.Combine(folder.FullName, "independent.zip");
            reopened.ExportZip(exported, registry.PersonalResources(reopened.Source));
            var roundTrip = new ThemePackage(exported, "independent");
            var theme = roundTrip.Themes.Single();
            Assert.NotEmpty(roundTrip.Resolve(theme, (string)theme.Original.Descendants("symbol").Single().Attribute("src")!).Bytes);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovesBoundPersonalThemeAndKeepsResourcesWhenRemovingOriginal(bool loseOriginal)
    {
        var folder = Directory.CreateTempSubdirectory("theme-removal-");
        try
        {
            string file = Path.Combine(folder.FullName, "test.xml");
            File.WriteAllText(Path.Combine(folder.FullName, "peak.svg"),
                """<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16"><path d="M0 16L8 0L16 16Z"/></svg>""");
            File.WriteAllText(file, """
                <rendertheme version="5">
                  <rule e="node" k="natural" v="peak"><symbol src="file:peak.svg"/></rule>
                </rendertheme>
                """);
            var registry = new ThemeRegistry(folder.FullName);
            var original = registry.Import(file).Single();
            var copy = ThemeEditDocument.Copy(original, "依赖原包的个人副本");
            registry.SavePersonal(copy);
            var id = copy.Source.Id;
            var map = Guid.NewGuid();
            registry.SetBinding(map, new(id, "", []), rememberCategories: true);
            registry.Remove(original.Id);
            registry = new ThemeRegistry(folder.FullName);
            Assert.DoesNotContain(registry.Themes, theme => theme.Id == original.Id);
            Assert.NotEmpty(registry.Compile(map)!.Images);
            var comparison = registry.OriginalTheme(registry.OpenPersonal(id).Source);
            Assert.Equal(original.Id, comparison!.Id);
            Assert.NotEmpty(registry.Inspect(comparison, "").Images);
            if (loseOriginal)
            {
                File.Delete(Path.Combine(folder.FullName, "VectorThemes", original.PackageHash + ".zip"));
                registry = new ThemeRegistry(folder.FullName);
            }
            registry.Remove(id);
            registry = new ThemeRegistry(folder.FullName);
            Assert.DoesNotContain(registry.Themes, theme => theme.Id == id);
            Assert.True(ThemeRegistry.IsBuiltIn(registry.GetBinding(map)!.ThemeId));
            Assert.Null(registry.GetCategoryPreferences(id, ""));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void ScopedTrailOverrideKeepsOtherTrailsAndSurvivesLocusExport()
    {
        var folder = Directory.CreateTempSubdirectory("theme-tag-scope-");
        try
        {
            var file = Path.Combine(folder.FullName, "original.xml");
            File.WriteAllText(file, """
                <rendertheme version="5">
                  <rule e="way" k="highway" v="path"><line stroke="#776655" stroke-width="2"/></rule>
                </rendertheme>
                """);
            var package = new ThemePackage(file, "fixture");
            var theme = package.Themes.Single();
            using var tags = JsonDocument.Parse("""{"highway":"path","name":"样本","sac_scale":"T3","surface":"rock","layer":0}""");
            var basic = ThemeFeatureCatalog.Resolve("roads", tags.RootElement)!;
            var feature = basic with { Tags = ThemeFeatureCatalog.Refinements(basic, tags.RootElement) };
            Assert.Equal(new[] { "sac_scale", "surface" }, feature.Tags.Select(tag => tag.Key));
            Assert.Equal("demanding_mountain_hiking", feature.Tags[0].Value);
            var edit = ThemeEditDocument.Copy(theme, "personal");
            var visual = ThemeVisualStyle.Default(feature, "shape") with { Color = "#112233" };
            ThemeFeatureCatalog.SetStyle(edit, feature, "shape", 0, 22, visual.Instructions(feature, "shape", edit.Root.Name.Namespace));
            var rule = ThemeFeatureCatalog.FindStyle(edit, feature, "shape")!;
            Assert.Equal("#112233", ThemeVisualStyle.FromRule(feature, "shape", rule).Color);
            Assert.Null(ThemeFeatureCatalog.FindStyle(edit, basic, "shape"));
            string zip = Path.Combine(folder.FullName, "scope.zip");
            edit.ExportZip(zip, package);
            var reloaded = new ThemePackage(zip, "roundtrip");
            var compiled = ThemeMapLibreCompiler.Compile(reloaded.Themes.Single(), reloaded, "");
            var original = Assert.Single(compiled.Layers, layer => Equals(layer.Paint.GetValueOrDefault("line-color"), "#776655"));
            var changed = Assert.Single(compiled.Layers, layer => Equals(layer.Paint.GetValueOrDefault("line-color"), "#112233"));
            Assert.Contains("\"!\"", JsonSerializer.Serialize(original.Filter));
            Assert.Contains("demanding_mountain_hiking", JsonSerializer.Serialize(original.Filter));
            Assert.Contains("\"T3\"", JsonSerializer.Serialize(changed.Filter));
            Assert.Contains("surface", JsonSerializer.Serialize(changed.Filter));
            Assert.Contains("rock", JsonSerializer.Serialize(changed.Filter));
            Assert.Contains("demanding_mountain_hiking|T3", reloaded.Themes.Single().ExportXml());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void PersonalIconsPersistAndValidateSvgDimensions()
    {
        var folder = Directory.CreateTempSubdirectory("personal-theme-icon-");
        try
        {
            string library = Path.Combine(folder.FullName, "library");
            string path = Path.Combine(folder.FullName, "summit.svg");
            File.WriteAllText(path, """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><path d="M2 20L12 4L22 20Z"/></svg>""");
            var icon = ThemeIconCatalog.ImportPersonal(path, library);
            Assert.Equal("summit", icon.Name);
            Assert.Equal(icon.Asset.Id, Assert.Single(ThemeIconCatalog.ReadPersonal(library)).Asset.Id);
            Assert.Equal(icon.Asset.Id, ThemeIconCatalog.ImportPersonal(path, library).Asset.Id);
            Assert.Single(Directory.EnumerateFiles(library));
            File.WriteAllText(path, """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 5000 24"/>""");
            Assert.Throws<InvalidDataException>(() => ThemeIconCatalog.ImportPersonal(path, library));
            Assert.Single(Directory.EnumerateFiles(library));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void LocusZipResourceReferencesMatchAndroidEntryNames()
    {
        var directory = Directory.CreateTempSubdirectory("theme-zip-paths-");
        try
        {
            string source = Path.Combine(directory.FullName, "source.zip");
            using (var zip = ZipFile.Open(source, ZipArchiveMode.Create))
            {
                using (var xml = new StreamWriter(zip.CreateEntry("outdoor/theme.xml").Open()))
                    xml.Write("""
                        <rendertheme version="5">
                          <rule e="node" k="natural" v="peak">
                            <symbol src="file:/Icons\Peak.svg"/>
                            <symbol src="file:icons/peak.svg"/>
                          </rule>
                        </rendertheme>
                        """);
                using var svg = new StreamWriter(zip.CreateEntry("outdoor/icons/peak.svg").Open());
                svg.Write("""<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16"/>""");
            }
            var package = new ThemePackage(source, "test");
            var edit = ThemeEditDocument.Copy(package.Themes.Single(), "copy");
            string output = Path.Combine(directory.FullName, "export.zip");
            edit.ExportZip(output, package);
            var exported = new ThemePackage(output, "export").Themes.Single();
            using var archive = ZipFile.OpenRead(output);
            var references = exported.Original.Descendants("symbol").Select(node => (string)node.Attribute("src")!).ToArray();
            Assert.Equal(references[0], references[1]);
            Assert.DoesNotContain('\\', references[0]);
            Assert.NotNull(archive.GetEntry("outdoor/" + references[0]["file:".Length..]));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(".zip")]
    [InlineData(".xml")]
    public void LocusExportMakesMenuDependenciesAvailableBeforeUse(string extension)
    {
        var directory = Directory.CreateTempSubdirectory("theme-menu-");
        try
        {
            string source = Path.Combine(directory.FullName, "source.xml");
            File.WriteAllText(source, """
                <rendertheme version="4">
                  <rule e="way" k="highway" v="path" cat="trail"><line stroke-width="2"/></rule>
                  <stylemenu id="demo" defaultlang="zh" defaultvalue="hike">
                    <layer id="hike" visible="true" parent="base"><overlay id="trail"/></layer>
                    <layer id="trail" enabled="true"><cat id="trail"/></layer>
                    <layer id="base"><cat id="base"/></layer>
                  </stylemenu>
                </rendertheme>
                """);
            var package = new ThemePackage(source, "test");
            var theme = package.Themes.Single();
            Assert.Contains(ThemeMapLibreCompiler.Compile(theme, package, "hike").Diagnostics,
                diagnostic => diagnostic.Feature == "stylemenu" && diagnostic.RuleId == "hike");
            var edit = ThemeEditDocument.Copy(theme, "copy");
            var target = Path.Combine(directory.FullName, "output" + extension);
            if (extension == ".zip") edit.ExportZip(target, package);
            else edit.ExportStandaloneXml(target, package);

            var reopened = new ThemePackage(target, "export").Themes.Single();
            Assert.Equal(4, reopened.Version);
            Assert.Equal("stylemenu", reopened.Original.Root!.Elements().First().Name.LocalName);
            Assert.Equal(new[] { "base", "trail", "hike" }, reopened.Menu.Select(layer => layer.Id));
            Assert.True(theme.Select("hike", null).Categories.SetEquals(reopened.Select("hike", null).Categories));
            Assert.DoesNotContain("trail", reopened.Select("hike", new Dictionary<string, bool> { ["trail"] = false }).Categories);
            Assert.Equal("rule", theme.Original.Root!.Elements().First().Name.LocalName);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("T1", "hiking")]
    [InlineData("T2", "mountain_hiking")]
    [InlineData("T3", "demanding_mountain_hiking")]
    [InlineData("T4", "alpine_hiking")]
    [InlineData("T5", "demanding_alpine_hiking")]
    [InlineData("T6", "difficult_alpine_hiking")]
    public void SacAliasesUseRealDifficultyInBothDirections(string compact, string osm)
    {
        string osmToken = JsonSerializer.Serialize(osm);
        string compactToken = JsonSerializer.Serialize(compact);
        Assert.Contains(osmToken, JsonSerializer.Serialize(ThemeMapLibreCompiler.Match(["sac_scale"], [compact])));
        Assert.Contains(compactToken, JsonSerializer.Serialize(ThemeMapLibreCompiler.Match(["sac_scale"], [osm])));
        Assert.DoesNotContain(osmToken, JsonSerializer.Serialize(ThemeMapLibreCompiler.Match(["surface"], [compact])));
        Assert.DoesNotContain(compactToken, JsonSerializer.Serialize(ThemeMapLibreCompiler.Match(["sac_scale"], ["~"])));
    }

    [Fact]
    public void RoadInstructionsUseNativeScalingAndMatchClosedLines()
    {
        using var xml = new MemoryStream(Encoding.UTF8.GetBytes("""
            <rendertheme version="5" base-stroke-width="2">
              <rule e="way" k="highway" v="residential" closed="yes">
                <line stroke="#223344" stroke-width="2" dy="1" stroke-dasharray="4,2"/>
                <line stroke-width="2" scale="none" stroke-linecap="butt"/>
                <line stroke-width="2" scale="all" stroke-dasharray="4,2"/>
              </rule>
            </rendertheme>
            """));
        var theme = MapsforgeThemeParser.Parse(xml, "test", "test", ThemePackage.EmptyHash, "theme.xml");
        var directory = Directory.CreateTempSubdirectory("theme-fidelity-");
        CompiledTheme compiled;
        try
        {
            string path = Path.Combine(directory.FullName, "theme.xml");
            File.WriteAllText(path, theme.ExportXml());
            compiled = ThemeMapLibreCompiler.Compile(theme, new ThemePackage(path, "test"), "");
        }
        finally { directory.Delete(recursive: true); }
        Assert.Equal(3, compiled.Layers.Length);
        var first = compiled.Layers[0];
        Assert.Contains("easyhiking:closed", JsonSerializer.Serialize(first.Filter));
        Assert.Equal("round", first.Layout["line-cap"]);
        Assert.Equal("round", first.Layout["line-join"]);
        Assert.StartsWith("""["step",["zoom"],4,13,6,14,9,""", JsonSerializer.Serialize(first.Paint["line-width"]));
        Assert.StartsWith("""["step",["zoom"],-2,13,-3,""", JsonSerializer.Serialize(first.Paint["line-offset"]));
        Assert.StartsWith("""["step",["zoom"],["literal",[1,0.5]],13,""", JsonSerializer.Serialize(first.Paint["line-dasharray"]));
        Assert.Equal(2d, compiled.Layers[1].Paint["line-width"]);
        Assert.Equal("butt", compiled.Layers[1].Layout["line-cap"]);
        Assert.Equal(new[] { 2d, 1d }, compiled.Layers[2].Paint["line-dasharray"]);
    }

    [Fact]
    public void RoadAliasesUseMapWriterEquivalentValues()
    {
        var oneway = JsonSerializer.Serialize(ThemeMapLibreCompiler.Match(["oneway"], ["yes"]));
        Assert.Contains("\"1\"", oneway);
        Assert.Contains("\"true\"", oneway);
        Assert.DoesNotContain("\"no\"", oneway);
    }

    [Theory]
    [InlineData("~", false)]
    [InlineData("-", true)]
    public void LocusNegativeRulesAcceptMissingKeysAndTestPresentValues(string marker, bool negated)
    {
        string comparison = """["==",["to-string",["get","access"]],"private"]""";
        string present = negated ? "[\"!\"," + comparison + "]" : comparison;
        Assert.Equal("""["any",["!",["has","access"]],""" + present + "]",
            JsonSerializer.Serialize(ThemeMapLibreCompiler.Match(["access"], [marker, "private"])));
    }

    [Fact]
    public void LocusTextPlacementAndCircleScalingSurviveThemeExport()
    {
        var directory = Directory.CreateTempSubdirectory("theme-locus-");
        try
        {
            string path = Path.Combine(directory.FullName, "theme.xml");
            File.WriteAllText(path, """
                <rendertheme version="5" base-stroke-width="2">
                  <rule e="way" k="highway" v="path">
                    <pathText k="name" repeat="false" repeat-gap="80" rotate="false"/>
                    <pathText k="name" text-orientation="left"/>
                  </rule>
                  <rule e="node" k="natural" v="peak">
                    <circle radius="3" stroke-width="1" scale-radius="true"/>
                    <circle radius="4" stroke-width="1"/>
                  </rule>
                </rendertheme>
                """);
            var package = new ThemePackage(path, "test");
            var edit = ThemeEditDocument.Copy(package.Themes.Single(), "revision");
            string exported = Path.Combine(directory.FullName, "export.xml");
            edit.ExportStandaloneXml(exported, package);
            var imported = new ThemePackage(exported, "test");
            var layers = ThemeMapLibreCompiler.Compile(imported.Themes.Single(), imported, "").Layers;
            var labels = layers.Where(layer => layer.Type == "symbol").ToArray();
            Assert.Equal(2, labels.Length);
            Assert.Equal("line", labels[0].Layout["symbol-placement"]);
            Assert.Equal(80d, labels[0].Layout["symbol-spacing"]);
            Assert.Equal("viewport", labels[0].Layout["text-rotation-alignment"]);
            Assert.Equal(false, labels[1].Layout["text-keep-upright"]);
            Assert.Equal(180d, labels[1].Layout["text-rotate"]);
            var circles = layers.Where(layer => layer.Type == "circle").ToArray();
            Assert.Equal(2, circles.Length);
            Assert.StartsWith("""["step",["zoom"],6,13,9,""", JsonSerializer.Serialize(circles[0].Paint["circle-radius"]));
            Assert.StartsWith("""["step",["zoom"],2,13,3,""", JsonSerializer.Serialize(circles[0].Paint["circle-stroke-width"]));
            Assert.Equal(4d, circles[1].Paint["circle-radius"]);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("n1", """{"type":"Point","coordinates":[1,5]}""", """{"shop":"supermarket"}""", "pois")]
    [InlineData("n2", """{"type":"Point","coordinates":[1,5]}""", """{"waterway":"waterfall"}""", "pois")]
    [InlineData("w1", """{"type":"LineString","coordinates":[[1,5],[2,5]]}""", """{"aerialway":"cable_car"}""", "map_lines")]
    [InlineData("w2", """{"type":"Polygon","coordinates":[[[1,5],[2,5],[2,4],[1,5]]]}""", """{"tourism":"zoo"}""", "landuse")]
    public void ThemedFeaturesReachVectorTiles(string id, string geometry, string tags, string expectedLayer)
    {
        using var feature = JsonDocument.Parse($$"""{"id":"{{id}}","geometry":{{geometry}},"properties":{{tags}}}""");
        var result = GeoDeskMvtCodec.Encode(new(1, 1, 0), [new(Guid.Empty, feature.RootElement)], default);
        Assert.Equal(1, result.Encoded);
        Assert.Contains(expectedLayer, Encoding.UTF8.GetString(result.Bytes));
    }

    [Fact]
    public void SymbolRulesFollowTagsAcrossSourceLayers()
    {
        var directory = Directory.CreateTempSubdirectory("theme-symbols-");
        try
        {
            string path = Path.Combine(directory.FullName, "theme.xml");
            File.WriteAllText(path, """
                <rendertheme version="5">
                  <rule e="any" k="amenity" v="shelter">
                    <symbol src="file:shelter.svg" symbol-height="16"/>
                  </rule>
                  <rule e="way" k="aerialway" v="cable_car">
                    <lineSymbol src="file:shelter.svg" symbol-height="16" repeat="true" repeat-gap="150"/>
                  </rule>
                  <rule e="way" k="natural" v="*">
                    <rule e="way" k="*" v="ridge|arete">
                      <lineSymbol src="file:shelter.svg" symbol-height="16"/>
                    </rule>
                  </rule>
                </rendertheme>
                """);
            File.WriteAllText(Path.Combine(directory.FullName, "shelter.svg"),
                """<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16"><rect width="16" height="16"/></svg>""");
            var package = new ThemePackage(path, "test");
            var compiled = ThemeMapLibreCompiler.Compile(package.Themes.Single(), package, "");
            Assert.Single(compiled.Images);
            var shelter = compiled.Layers.Where(layer => layer.RuleId == "r1").ToArray();
            Assert.Contains(shelter, layer => layer.SourceLayer == "pois");
            Assert.Contains(shelter, layer => layer.SourceLayer == "buildings");
            Assert.Contains(shelter, layer => layer.SourceLayer == "map_lines" &&
                (string)layer.Layout["symbol-placement"] == "line-center");
            Assert.DoesNotContain(shelter, layer => layer.SourceLayer == "city_admin_labels");
            Assert.Contains(compiled.Layers, layer => layer.RuleId == "r2" && layer.SourceLayer == "map_lines" &&
                (double)layer.Layout["symbol-spacing"] == 150);
            Assert.Contains(compiled.Layers, layer => layer.RuleId == "r3.1" && layer.SourceLayer == "map_lines" &&
                JsonSerializer.Serialize(layer.Filter).Contains("arete", StringComparison.Ordinal));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void RelationSelectorsSurviveExportAndCompileForBothMapFormats()
    {
        var directory = Directory.CreateTempSubdirectory("theme-relations-");
        try
        {
            string source = Path.Combine(directory.FullName, "original.xml");
            File.WriteAllText(source, """
                <rendertheme version="5">
                  <rule e="way" k="route" v="hiking">
                    <line stroke="#7561b2" stroke-width="2"/>
                    <rule e="way" k="highway" v="path">
                      <line stroke="#994422" stroke-dasharray="4,2"/>
                    </rule>
                  </rule>
                  <rule e="way" k="route_label_hiking" v="yes">
                    <pathText k="name_hike" font-size="12"/>
                  </rule>
                  <rule e="way" k="boundary" v="protected_area">
                    <area fill="#c8d8ae"/>
                  </rule>
                </rendertheme>
                """);
            var originalPackage = new ThemePackage(source, "test");
            var original = originalPackage.Themes.Single();
            var edit = ThemeEditDocument.Copy(original, "revision");
            string exported = Path.Combine(directory.FullName, "export.xml");
            edit.ExportStandaloneXml(exported, originalPackage);
            Assert.Contains("k=\"route\" v=\"hiking\"", File.ReadAllText(exported));
            var imported = new ThemePackage(exported, "test");
            var layers = ThemeMapLibreCompiler.Compile(imported.Themes.Single(), imported, "").Layers;
            var routes = Assert.Single(layers, layer => layer.RuleId == "r1");
            Assert.Equal("routes", routes.SourceLayer);
            string routeFilter = JsonSerializer.Serialize(routes.Filter);
            Assert.Contains("route_hiking", routeFilter);
            Assert.Contains("walking", routeFilter);
            Assert.Contains("route_label_hiking", routeFilter);
            Assert.Equal("roads", Assert.Single(layers, layer => layer.Type == "line" &&
                JsonSerializer.Serialize(layer.Filter).Contains("highway", StringComparison.Ordinal)).SourceLayer);
            var label = Assert.Single(layers, layer => layer.RuleId == "r2");
            Assert.Equal("routes", label.SourceLayer);
            Assert.Contains("name_hike", JsonSerializer.Serialize(label.Layout["text-field"]));
            Assert.Equal("landuse", Assert.Single(layers, layer => layer.RuleId == "r3").SourceLayer);
            Assert.Contains("network_hike", JsonSerializer.Serialize(ThemeMapLibreCompiler.Match(["hknetwork"], ["rwn"])));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void ExportOmitsDisabledInstructionsAndKeepsNativeParameters()
    {
        using var xml = new MemoryStream(Encoding.UTF8.GetBytes("""
            <rendertheme version="5">
              <rule e="way" k="highway" v="primary">
                <line stroke-width="2" scale="all"/>
                <line stroke-width="3" stroke-dasharray="5,2"/>
              </rule>
            </rendertheme>
            """));
        var theme = MapsforgeThemeParser.Parse(xml, "test", "test", ThemePackage.EmptyHash, "theme.xml");
        var edit = ThemeEditDocument.Copy(theme, "copy");
        var first = edit.Parse().Rules.Single().Instructions[0];
        edit.UpdateAttribute(first.Id, ThemeEditDocument.Extension("enabled"), "false");
        var line = edit.ExportXml().Descendants("line").Single();
        Assert.Equal("5,2", (string?)line.Attribute("stroke-dasharray"));
        Assert.DoesNotContain("urn:easyhiking:theme-edit", edit.ExportXml().ToString());
    }
}
