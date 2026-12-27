using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace PlcSimulator.Integration.Tests;

public class AppEntryPointTests
{
    [Fact]
    public void PlcSimulatorApp_EntryPoint_HasSTAThreadAttribute()
    {
        string appDllPath = LocateCompiledAppAssembly();
        Assert.True(File.Exists(appDllPath), $"未找到编译产物：{appDllPath}");

        using FileStream stream = File.OpenRead(appDllPath);
        using var peReader = new PEReader(stream);

        CorHeader? corHeader = peReader.PEHeaders.CorHeader;
        Assert.NotNull(corHeader);
        Assert.NotEqual(0, corHeader.EntryPointTokenOrRelativeVirtualAddress);

        EntityHandle entryHandle = MetadataTokens.EntityHandle(corHeader.EntryPointTokenOrRelativeVirtualAddress);
        Assert.Equal(HandleKind.MethodDefinition, entryHandle.Kind);

        MetadataReader reader = peReader.GetMetadataReader();
        MethodDefinition entryMethod = reader.GetMethodDefinition((MethodDefinitionHandle)entryHandle);

        bool hasStaThread = false;
        foreach (CustomAttributeHandle caHandle in entryMethod.GetCustomAttributes())
        {
            CustomAttribute ca = reader.GetCustomAttribute(caHandle);
            if (ca.Constructor.Kind == HandleKind.MemberReference)
            {
                MemberReference ctorRef = reader.GetMemberReference((MemberReferenceHandle)ca.Constructor);
                if (ctorRef.Parent.Kind == HandleKind.TypeReference)
                {
                    TypeReference typeRef = reader.GetTypeReference((TypeReferenceHandle)ctorRef.Parent);
                    string ns = reader.GetString(typeRef.Namespace);
                    string name = reader.GetString(typeRef.Name);
                    if (ns == "System" && name == "STAThreadAttribute")
                    {
                        hasStaThread = true;
                        break;
                    }
                }
            }
        }

        Assert.True(
            hasStaThread,
            $"PlcSimulator.App 入口方法 {reader.GetString(entryMethod.Name)} 必须标注 [STAThread]，否则 WinForms DragDrop/OLE 注册会在启动时崩溃。");
    }

    private static string LocateCompiledAppAssembly()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string configuration = dir.Parent?.Name is "Release" or "Debug" ? dir.Parent.Name : "Release";

        DirectoryInfo? repoRoot = dir;
        while (repoRoot is not null && !File.Exists(Path.Combine(repoRoot.FullName, "PlcSimulator.slnx")))
        {
            repoRoot = repoRoot.Parent;
        }

        Assert.NotNull(repoRoot);

        string preferred = Path.Combine(
            repoRoot.FullName,
            "PlcSimulator.App",
            "bin",
            configuration,
            "net10.0-windows",
            "PlcSimulator.App.dll");
        if (File.Exists(preferred))
        {
            return preferred;
        }

        string fallbackConfig = configuration == "Release" ? "Debug" : "Release";
        return Path.Combine(
            repoRoot.FullName,
            "PlcSimulator.App",
            "bin",
            fallbackConfig,
            "net10.0-windows",
            "PlcSimulator.App.dll");
    }
}
