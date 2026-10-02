using System.Reflection;
using System.Text;

namespace Beutl.JsonDiscriminator;

internal class TypeNameParser
{
    private readonly List<Token> _tokens;
    private readonly Func<string, string, Type?> _aliasResolver;
    private string? _assemblyName;
    private Assembly? _assembly;
    private string? _namespace;

    // aliasResolver takes the assembly name and the full name (in Type.FullName form) of a type definition that
    // does not resolve, and returns the type that gives it as a former name.
    public TypeNameParser(List<Token> tokens, Func<string, string, Type?>? aliasResolver = null)
    {
        _tokens = tokens;
        _aliasResolver = aliasResolver ?? TypeFormat.FindAlias;
    }

    // Whether Parse resolved part of the name, such as a type argument, through a former name. Such a result changes
    // once a type with that name loads, which then takes its place.
    public bool UsedFormerName { get; private set; }

    // An unloaded package's assembly stays listed until its load context is collected, and a newer build with the
    // same name can load meanwhile. The name means the first copy still loaded, and the first copy when none is, so
    // that an unloaded type is still found and rejected (b-editor/beutl#5381).
    private static Assembly? DefaultAssemblyResolver(string s)
    {
        Assembly? first = null;
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name != s)
            {
                continue;
            }

            if (!TypeFormat.IsUnloadedAssembly(assembly))
            {
                return assembly;
            }

            first ??= assembly;
        }

        return first;
    }

    public Type? Parse()
    {
        Token[] asmTokens = TakeAssemblyTokens(_tokens).ToArray();
        _assemblyName = string.Concat(asmTokens
            .Where(x => x.Type is not (TokenType.BeginAssembly or TokenType.EndAssembly))
            .Select(x => x.Text));
        _assembly = DefaultAssemblyResolver(_assemblyName);

        Token[] nsTokens = TakeNamespaceTokens(_tokens.Skip(asmTokens.Length)).ToArray();
        _namespace = ParseNamespace(nsTokens);

        Token[] typeTokens = _tokens.Skip(asmTokens.Length + nsTokens.Length).ToArray();
        return ParseNestedType(typeTokens, out _);
    }

    private static string ConcatTokens(ReadOnlySpan<Token> tokens)
    {
        var sb = new StringBuilder();
        foreach (Token item in tokens)
        {
            sb.Append(item.Text);
        }

        return sb.ToString();
    }

    private static IEnumerable<Token> TakeAssemblyTokens(IEnumerable<Token> tokens)
    {
        foreach (Token item in tokens)
        {
            if (item.Type is TokenType.BeginAssembly or TokenType.EndAssembly or TokenType.Part or TokenType.Period)
            {
                yield return item;
                if (item.Type is TokenType.EndAssembly)
                {
                    yield break;
                }
            }
        }
    }

    private static IEnumerable<Token> TakeNamespaceTokens(IEnumerable<Token> tokens)
    {
        int colonCount = 0;
        foreach (Token item in tokens)
        {
            if (item.Type is TokenType.Period or TokenType.Part or TokenType.Colon)
            {
                if (item.Type is TokenType.Colon)
                {
                    colonCount++;
                    if (colonCount == 1)
                    {
                        continue;
                    }
                    else if (colonCount == 2)
                    {
                        // コロンが二連続 -> "global::XXX"
                        yield return item;
                        yield break;
                    }
                }

                if (colonCount == 1)
                {
                    yield break;
                }

                yield return item;
            }
        }
    }

    private string? ParseNamespace(Token[] tokens)
    {
        if (tokens.Length == 0)
