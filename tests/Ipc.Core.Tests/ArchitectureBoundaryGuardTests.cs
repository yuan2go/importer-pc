using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class ArchitectureBoundaryGuardTests : CoreRegression
{
    static readonly string[] SharedProjects =
    [
        "Ipc.Platform", "Ipc.Operations", "Ipc.Assembly", "Ipc.Desktop", "Ipc.Application.ParcelFlow",
        "Ipc.Application.ParcelFlow.Desktop", "Ipc.Integrations.SportmasterRcs",
        "Ipc.Application.Contracts", "Ipc.Operations.Desktop"
    ];

    [TestMethod]
    public void SharedSourceContainsOnlyTheRegisteredSportmasterLiterals()
    {
        var root = RepositoryRoot();
        var expected = new[]
        {
            """src/Ipc.Application.ParcelFlow.Desktop/BusinessDesktopProfile.cs|internal static BusinessDesktopProfile Station { get; } = new("sportmaster", "SM 供包业务")""",
            """src/Ipc.Application.ParcelFlow/ParcelStorageFormat.cs|internal const string LegacyStationStorageId = "sportmaster";""",
            """src/Ipc.Assembly/ParcelAssembly.cs|"sportmaster",""",
            """src/Ipc.Desktop/ParcelApp.xaml.cs|const string ApplicationId = "sportmaster";""",
            """src/Ipc.Platform/ProductDeploymentProfile.cs|internal static ProductDeploymentProfile IsolatedWorkstation { get; } = new("sportmaster")"""
        };
        var found = new List<string>();
        foreach (var project in SharedProjects)
        {
            var projectDirectory = Path.Combine(root, "src", project);
            foreach (var file in Sources(projectDirectory))
            {
                var path = Path.GetRelativePath(root, file).Replace('\\', '/');
                foreach (var line in File.ReadLines(file))
                    foreach (Match _ in Regex.Matches(line, "\"sportmaster\""))
                        found.Add(path + "|" + line.Trim());
            }
        }
        CollectionAssert.AreEquivalent(expected, found.ToArray());
    }

    [TestMethod]
    public void SharedContractsExcludeRetiredProductLiterals()
    {
        var directory = Path.Combine(RepositoryRoot(), "src", "Ipc.Application.Contracts");
        var violations = Sources(directory)
            .Where(file => Regex.IsMatch(File.ReadAllText(file), "\"(?:direct-plc|wcs-to-plc)\""))
            .Select(Path.GetFileName).ToArray();
        Assert.IsEmpty(violations, string.Join(", ", violations));
    }

    [TestMethod]
    public void ProjectDependencyDagRespectsLayeredArchitecture()
    {
        var source = Path.Combine(RepositoryRoot(), "src");
        var projectPaths = Directory.EnumerateDirectories(source)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.csproj"))
            .ToDictionary(path => Path.GetFullPath(path), path => XDocument.Load(path), StringComparer.OrdinalIgnoreCase);
        Assert.IsNotEmpty(projectPaths);

        var graph = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, document) in projectPaths)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            graph.Add(name, document.Descendants("ProjectReference")
                .SelectMany(reference => ResolveReference(path, reference, document, projectPaths.Keys))
                .Select(Path.GetFileNameWithoutExtension)
                .Select(target => target!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray());
        }

        var wpfProjects = projectPaths.Where(entry => entry.Value.Descendants("UseWPF")
                .Any(property => property.Value.Equals("true", StringComparison.OrdinalIgnoreCase)))
            .Select(entry => Path.GetFileNameWithoutExtension(entry.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (sourceProject, targets) in graph)
            foreach (var target in targets)
                Assert.IsFalse(IsForbiddenReference(sourceProject, target, wpfProjects.Contains(target)), $"{sourceProject} -> {target}");

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new List<string>();
        foreach (var project in graph.Keys) Visit(project);

        void Visit(string project)
        {
            Assert.IsFalse(visiting.Contains(project, StringComparer.OrdinalIgnoreCase),
                $"Project reference cycle: {string.Join(" -> ", visiting.Append(project))}");
            if (!visited.Add(project)) return;
            visiting.Add(project);
            foreach (var target in graph[project]) Visit(target);
            visiting.RemoveAt(visiting.Count - 1);
        }
    }

    static string[] ResolveReference(string project, XElement reference, XDocument document, ICollection<string> projects)
    {
        var include = (string?)reference.Attribute("Include");
        Assert.IsFalse(string.IsNullOrWhiteSpace(include), $"Missing ProjectReference Include in {project}");
        // The assembly roots select their business at build time. Evaluate that
        // declared selection while still including references from all item groups.
        const string businessModule = "$(BusinessModule)";
        string[] includes = [include!];
        if (include!.Contains(businessModule, StringComparison.Ordinal))
        {
            var modules = document.Descendants("BusinessModule").Select(property => property.Value)
                .Concat(document.Descendants().Attributes("Condition").SelectMany(condition =>
                    Regex.Matches(condition.Value, @"'\$\(BusinessModule\)'\s*==\s*'([^']+)'")
                        .Select(match => match.Groups[1].Value)))
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            Assert.IsNotEmpty(modules, $"{project} does not declare a business module for {include}");
            includes = modules.Select(module => include.Replace(businessModule, module, StringComparison.Ordinal)).ToArray();
        }

        return includes.Select(target =>
        {
            Assert.IsFalse(target.Contains("$(", StringComparison.Ordinal), $"Unresolved project reference {target} in {project}");
            var fullPath = Path.GetFullPath(target.Replace('\\', '/'), Path.GetDirectoryName(project)!);
            Assert.IsTrue(projects.Contains(fullPath), $"{project} references missing project {target}");
            return fullPath;
        }).ToArray();
    }

    static bool IsForbiddenReference(string source, string target, bool wpf)
    {
        var application = target.StartsWith("Ipc.Application.", StringComparison.OrdinalIgnoreCase);
        var operations = target.StartsWith("Ipc.Operations", StringComparison.OrdinalIgnoreCase);
        var desktop = target.Split('.').Contains("Desktop", StringComparer.OrdinalIgnoreCase);
        wpf |= target.Equals("Ipc.Presentation.Wpf", StringComparison.OrdinalIgnoreCase);
        var deviceOrIntegration = target.StartsWith("Ipc.Drivers", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("Ipc.Integrations", StringComparison.OrdinalIgnoreCase);
        return source switch
        {
            "Ipc.Platform" or "Ipc.Platform.Storage" or "Ipc.Diagnostics" or "Ipc.Application.Contracts" =>
                application || operations || desktop || wpf || deviceOrIntegration,
            "Ipc.Operations" or "Ipc.Application.ParcelFlow" =>
                target.StartsWith("Ipc.Application.Sportmaster", StringComparison.OrdinalIgnoreCase) || wpf,
            _ => false
        };
    }


    static IEnumerable<string> Sources(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory))
            if (Path.GetExtension(path) is ".cs" or ".xaml" or ".csproj" or ".json" or ".props" or ".targets" or ".resx")
                yield return path;
        foreach (var child in Directory.EnumerateDirectories(directory))
            if (Path.GetFileName(child) is not ("bin" or "obj" or ".artifacts") &&
                !File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint))
                foreach (var path in Sources(child)) yield return path;
    }
}
