using System.Text;
using System.Xml.Linq;
using HikingGuide.Infrastructure.Maps.Themes;

namespace HikingGuide.Infrastructure.Tests;

public sealed class ThemePresetTests
{
    private const string Xml = """
        <rendertheme xmlns="http://mapsforge.org/renderTheme" version="5">
          <stylemenu id="modes" defaultlang="en" defaultvalue="a">
            <layer id="a" visible="true"><name lang="zh" value="徒步"/><cat id="a"/><overlay id="decoration"/></layer>
            <layer id="same" visible="true"><name lang="zh" value="户外"/><cat id="equivalent"/><overlay id="decoration"/></layer>
            <layer id="b" visible="true"><name lang="zh" value="骑行"/><cat id="b"/></layer>
            <layer id="decoration" enabled="true"><cat id="decor"/></layer>
          </stylemenu>
          <rule e="way" k="access" v="~|yes">
            <rule e="way" k="highway" v="path">
              <rule e="way" k="*" v="*" zoom-min="12" zoom-max="15">
                <line cat="a" stroke="#333333" stroke-width="5"/>
                <line cat="equivalent" stroke-width="5" stroke="#333333"/>
                <line cat="b" stroke="#A64466" stroke-width="5"/>
                <line stroke="#CCCCCC" stroke-width="2" stroke-dasharray="4,2"/>
              </rule>
              <rule e="way" k="surface" v="unpaved" zoom-min="16">
                <line stroke="#786654" stroke-width="3"/>
                <pathText k="ref" cat="decor" font-size="11"/>
                <pathText k="name" font-size="14"/>
              </rule>
            </rule>
          </rule>
        </rendertheme>
        """;

    [Fact]
    public void IdenticalModesMergeWhilePreservingEveryPassAndCondition()
    {
        var directory = Directory.CreateTempSubdirectory("theme-presets-");
        try
        {
            string path = Path.Combine(directory.FullName, "theme.xml");
            File.WriteAllText(path, Xml);
            var package = new ThemePackage(path, "示例");
            var theme = Assert.Single(package.Themes);
            var pathFeature = ThemeFeatureCatalog.All.First(feature => feature.Key == "highway" && feature.Value == "path");
            var presets = ThemeImportedStyles.For(pathFeature, [(theme, package)]);
            Assert.Equal(2, presets.Count);
            var same = Assert.Single(presets, p => p.Modes.Length == 2);
            Assert.Equal(new[] { "徒步", "户外" }, same.Modes);
            Assert.Equal(3, same.Shape.Sum(pass => pass.Instructions.Length));
            Assert.Equal(2, same.Names.Sum(pass => pass.Instructions.Length));
            Assert.Equal((12, 22), (same.Minimum, same.Maximum));
            Assert.Contains(same.Shape.SelectMany(pass => pass.Conditions),
                rule => (string?)rule.Attribute("k") == "surface");
            Assert.Contains(same.Shape.SelectMany(pass => pass.Conditions),
                rule => (string?)rule.Attribute("k") == "access");
            Assert.Single(presets.Single(p => p.Modes.Contains("骑行")).Names.SelectMany(pass => pass.Instructions));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(".zip")]
    [InlineData(".xml")]
    public void ExportReimportRestoresWholeOverrideAndDrawingMetadata(string extension)
    {
        var directory = Directory.CreateTempSubdirectory("theme-presets-export-");
        try
        {
            string path = Path.Combine(directory.FullName, "theme.xml");
            File.WriteAllText(path, Xml);
            var package = new ThemePackage(path, "示例");
            var theme = Assert.Single(package.Themes);
            var feature = ThemeFeatureCatalog.All.First(feature => feature.Key == "highway" && feature.Value == "path");
            var preset = ThemeImportedStyles.For(feature, [(theme, package)]).Single(p => p.Modes.Length == 2);
            var doc = ThemeEditDocument.Copy(theme, "个人");
            foreach (string channel in new[] { "shape", "name" })
                ThemeFeatureCatalog.SetStyle(doc, feature, channel, 0, 22,
                    preset.RulesFor(channel, doc.Root.Name.Namespace, item =>
                    {
                        var result = new XElement(item);
                        result.Attribute("cat")?.Remove();
                        result.SetAttributeValue(ThemeEditDocument.Extension("opacity"), "0.6");
                        return result;
                    }), compound: true);
            string output = Path.Combine(directory.FullName, "out" + extension);
            if (extension == ".zip") doc.ExportZip(output, package); else doc.ExportStandaloneXml(output, package);
            var reopened = new ThemePackage(output, "重新导入");
            var imported = Assert.Single(reopened.Themes);
            var rules = imported.Rules.Where(rule => rule.Xml.Attribute(ThemeFeatureCatalog.Compound) is not null).ToArray();
            Assert.Equal(2, rules.Length);
            Assert.Equal(5, rules.SelectMany(rule => rule.Flatten()).Sum(rule => rule.Instructions.Length));
            Assert.All(rules.SelectMany(rule => rule.Flatten()).SelectMany(rule => rule.Instructions),
                item => Assert.Equal("0.6", (string?)item.Xml.Attribute(ThemeEditDocument.Extension("opacity"))));
            var before = ThemeMapLibreCompiler.Compile(doc.Parse(), package, theme.DefaultMode);
            var after = ThemeMapLibreCompiler.Compile(imported, reopened, imported.DefaultMode);
            Assert.Equal(before.Layers.Select(layer => layer.Type), after.Layers.Select(layer => layer.Type));
            Assert.Equal(
                before.Layers.Select(layer => System.Text.Json.JsonSerializer.Serialize(layer.Paint)),
                after.Layers.Select(layer => System.Text.Json.JsonSerializer.Serialize(layer.Paint)));
        }
        finally { directory.Delete(recursive: true); }
    }
}
