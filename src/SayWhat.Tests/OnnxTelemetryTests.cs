using System.Reflection;
using System.Reflection.Emit;
using Microsoft.ML.OnnxRuntime;
using SayWhat.Engines.Lite;

namespace SayWhat.Tests;

public class OnnxTelemetryTests
{
    private const BindingFlags AllDeclared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(code => code.Value);

    [Fact]
    public void Engines_CreateSessionsOnlyWhereTelemetryIsTurnedOffFirst()
    {
        var creators = typeof(OnnxSeq2SeqModel).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(AllDeclared).Cast<MethodBase>().Concat(type.GetConstructors(AllDeclared)))
            .Select(method => (Method: method, Calls: CalledMethods(method).ToList()))
            .Where(entry => entry.Calls.Exists(CreatesSession))
            .ToList();

        Assert.NotEmpty(creators);
        Assert.All(creators, entry =>
        {
            var disabledAt = entry.Calls.FindIndex(DisablesTelemetry);
            Assert.True(
                disabledAt >= 0 && disabledAt < entry.Calls.FindIndex(CreatesSession),
                $"{entry.Method.DeclaringType}.{entry.Method.Name} creates an InferenceSession with telemetry on");
        });
    }

    [Fact]
    public void OtherProductProjects_DoNotUseOnnxRuntime()
    {
        var users = Directory.GetDirectories(RepoPaths.SrcDirectory, "SayWhat.*")
            .Where(project => !project.EndsWith(".Tests", StringComparison.Ordinal))
            .Where(project => Path.GetFileName(project) != "SayWhat.Engines")
            .SelectMany(project => Directory.EnumerateFiles(project, "*.cs*", SearchOption.AllDirectories))
            .Where(file => Path.GetExtension(file) is ".cs" or ".csproj")
            .Where(file => !Path.GetRelativePath(RepoPaths.SrcDirectory, file)
                .Split(Path.DirectorySeparatorChar)
                .Any(part => part is "bin" or "obj"))
            .Where(file => File.ReadAllText(file).Contains("Microsoft.ML.OnnxRuntime", StringComparison.Ordinal));

        Assert.Empty(users);
    }

    private static bool CreatesSession(MethodBase called) =>
        called.IsConstructor && called.DeclaringType == typeof(InferenceSession);

    private static bool DisablesTelemetry(MethodBase called) =>
        called.DeclaringType == typeof(OrtEnv) && called.Name == nameof(OrtEnv.DisableTelemetryEvents);

    private static IEnumerable<MethodBase> CalledMethods(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray() ?? [];
        var typeArguments = method.DeclaringType!.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        for (var at = 0; at < il.Length;)
        {
            short value = il[at++];
            if (value == 0xFE)
            {
                value = unchecked((short)(0xFE00 | il[at++]));
            }

            var operand = OpCodesByValue[value].OperandType;
            if (operand == OperandType.InlineMethod)
            {
                yield return method.Module.ResolveMethod(BitConverter.ToInt32(il, at), typeArguments, methodArguments)!;
            }

            at += operand switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, at)),
                _ => 4,
            };
        }
    }
}
