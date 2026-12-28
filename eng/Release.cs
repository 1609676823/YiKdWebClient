#:property PublishAot=false
// 在仓库根目录执行：dotnet run --file eng/Release.cs -- pack
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

const string project = "YiKdWebClient/YiKdWebClient.csproj";
const string tests = "YiKdWebClient.Tests/YiKdWebClient.Tests.csproj";
const string output = "artifacts/release";
const string assembly = "YiKdWebClient.dll";

if (args is not ["pack" or "github" or "gitee"])
    throw new ArgumentException("Usage: dotnet run --file eng/Release.cs -- pack|github|gitee");

// 用 MSBuild 求值，并明确清除仅用于本地调试的框架筛选。
var properties = JsonDocument.Parse(Run(true, "dotnet", "msbuild", project, "-nologo",
    "-p:Configuration=Release", "-p:LibraryFrameworks=", "-getProperty:PackageVersion,TargetFrameworks"))
    .RootElement.GetProperty("Properties");
var version = properties.GetProperty("PackageVersion").GetString()!;
if (!Version.TryParse(version, out var number) || number.Build < 0 || number.ToString() != version)
    throw new InvalidDataException($"Expected a stable three- or four-part version, got '{version}'.");
var frameworks = properties.GetProperty("TargetFrameworks").GetString()!
    .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
if (frameworks.Length == 0) throw new InvalidDataException("Missing TargetFrameworks.");

var tag = $"v{version}";
var archive = $"YiKdWebClient-{tag}.zip";
var destination = Path.Combine(output, archive);
// NuGet 会省略第四段为 0 的版本号；程序集则总是有四段。
var nugetVersion = number.Revision == 0 ? number.ToString(3) : version;
var package = $"YiKdWebClient.{nugetVersion}.nupkg";
var assemblyVersion = number.Revision < 0 ? new Version(version + ".0") : number;

var work = Directory.CreateTempSubdirectory("YiKdWebClient-");
try
{
    Run(false, "dotnet", "test", tests, "-c", "Release", "--nologo",
        "--artifacts-path", work.FullName, "-p:LibraryFrameworks=net10.0",
        "-p:ContinuousIntegrationBuild=true", "--", "RunConfiguration.TreatNoTestsAsError=true");
    Run(false, "dotnet", "pack", project, "-c", "Release", "--nologo",
        "--artifacts-path", work.FullName, "-p:LibraryFrameworks=", "-p:ContinuousIntegrationBuild=true",
        "-p:CopyLocalLockFileAssemblies=true");

    var nupkg = Path.Combine(work.FullName, "package", "release", package);
    using var nuget = ZipFile.OpenRead(nupkg);
    using var spec = nuget.GetEntry("YiKdWebClient.nuspec")!.Open();
    var metadata = XDocument.Load(spec).Root!.Elements().Single(e => e.Name.LocalName == "metadata");
    if (metadata.Element(metadata.Name.Namespace + "version")?.Value != nugetVersion ||
        nuget.GetEntry("README.md") is null)
        throw new InvalidDataException($"Incorrect NuGet metadata: {package}");

    var files = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
        [package] = nupkg, ["LICENSE"] = "LICENSE", ["README.md"] = "YiKdWebClient/README.md"
    };
    foreach (var tfm in frameworks)
    {
        var dir = Path.Combine(work.FullName, "bin", "YiKdWebClient", "release_" + tfm);
        var dll = Path.Combine(dir, assembly);
        if (AssemblyName.GetAssemblyName(dll).Version != assemblyVersion)
            throw new InvalidDataException($"Assembly version mismatch: {tfm}");
        using var packed = nuget.GetEntry($"lib/{tfm}/{assembly}")?.Open()
            ?? throw new InvalidDataException($"Missing {tfm} in {package}.");
        if (!SHA256.HashData(packed).SequenceEqual(SHA256.HashData(File.ReadAllBytes(dll))))
            throw new InvalidDataException($"NuGet DLL mismatch: {tfm}");

        // 只收集本次库构建的 DLL 和 XML 文档，排除测试程序集、配置及本地文件。
        foreach (var file in Directory.EnumerateFiles(dir, "*.dll", SearchOption.AllDirectories))
            files.Add($"{tfm}/{Path.GetRelativePath(dir, file).Replace('\\', '/')}", file);
        files.Add($"{tfm}/YiKdWebClient.xml", Path.ChangeExtension(dll, ".xml"));
    }

    var temp = Path.Combine(work.FullName, archive);
    using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
        foreach (var (name, file) in files)
            zip.CreateEntryFromFile(file, $"{tag}/{name}");

    using (var zip = ZipFile.OpenRead(temp))
        foreach (var (name, file) in files)
        {
            using var entry = zip.GetEntry($"{tag}/{name}")!.Open();
            using var source = File.OpenRead(file);
            if (source.Length == 0 || !SHA256.HashData(entry).SequenceEqual(SHA256.HashData(source)))
                throw new InvalidDataException($"ZIP verification failed: {name}");
        }
    Directory.CreateDirectory(output);
    File.Move(temp, destination, overwrite: true);
    Console.WriteLine($"Verified {frameworks.Length} frameworks, {files.Keys.Count(n => n.EndsWith(".dll"))} DLLs, {package}.");
}
finally
{
    work.Delete(recursive: true);
}

var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(destination)));
Console.WriteLine($"{destination}  SHA256={digest}");
if (args[0] == "github")
{
    File.AppendAllText(Environment.GetEnvironmentVariable("GITHUB_OUTPUT")!,
        $"tag={tag}\narchive={archive}\nsha256={digest}\n");
}
if (args[0] == "gitee")
{
    // Gitee Go 通过工作区的 GITEE_PARAMS 向下游原生发行插件传值。
    var branch = Environment.GetEnvironmentVariable("GITEE_BRANCH");
    var commit = Run(true, "git", "rev-parse", "HEAD").Trim();
    // 使用提交号而非分支或可变标签，确保重建后仍能下载对应源码。
    var src = $"https://gitee.com/lnsyzjw/yi-kd-web-client/repository/archive/{commit}";
    File.WriteAllText(Path.Combine(output, "notes.md"), $"""
        **{archive}**：多框架 DLL、XML 文档及 NuGet 包。构建：{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC。

        本次构建源码：[ZIP]({src}.zip) · [tar.gz]({src}.tar.gz)（下方 Source code 对应版本标签）。

        构建提交：{commit}

        编译包 SHA-256: {digest}
        """);
    // 只有 master 的非 PR 构建可发布。同版本仅替换编译 ZIP 和说明，不移动标签。
    var skip = branch != "master" || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITEE_PULL_ID"))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITEE_PULL_REQUEST_ID"));
    Console.WriteLine($"Gitee: branch={branch}, tag={tag}, skip={skip}");
    File.AppendAllText("GITEE_PARAMS",
        $"RELEASE_TAG={tag}\nRELEASE_ARCHIVE={archive}\nRELEASE_SHA256={digest}\n" +
        $"RELEASE_COMMIT={commit}\nRELEASE_SKIP={(skip ? "yes" : "no")}\n");
}

static string Run(bool capture, string command, params string[] arguments)
{
    Console.WriteLine($"> {command} {string.Join(' ', arguments)}");
    var start = new ProcessStartInfo(command) { RedirectStandardOutput = capture };
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    using var process = Process.Start(start)!;
    var result = capture ? process.StandardOutput.ReadToEnd() : "";
    process.WaitForExit();
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"{command} exited with {process.ExitCode}. {result}");
    return result;
}
