using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using TeamsFast.ExportFixtures;

// Writes the shared JSON test vectors that the Android and iOS ports are checked against.
// Usage: dotnet run --project tools/export-fixtures -- mobile/fixtures
var outDir = args.Length > 0 ? args[0] : Path.Combine("mobile", "fixtures");
Directory.CreateDirectory(outDir);

var options = new JsonSerializerOptions
{
    WriteIndented = true,
    NewLine = "\n",
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
};

foreach (var (area, cases) in Fixtures.All())
{
    var root = new JsonObject
    {
        ["area"] = area,
        ["version"] = 1,
        ["cases"] = cases,
    };
    var text = root.ToJsonString(options).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    var path = Path.Combine(outDir, area + ".json");
    File.WriteAllText(path, text, new UTF8Encoding(false));
    Console.WriteLine($"{path}: {cases.Count} cases");
}

return 0;
