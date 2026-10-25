using System.Collections.ObjectModel;

namespace Beutl.Graphics.Shaders;

public sealed partial class SkslSource
{
    private sealed class CurrentPixelValidator
    {
        private static readonly HashSet<string> s_precisionQualifiers =
            new(StringComparer.Ordinal) { "lowp", "mediump", "highp" };

        private static readonly HashSet<string> s_valueTypes = new(StringComparer.Ordinal)
        {
            "bool",
            "int", "int2", "int3", "int4",
            "uint", "uint2", "uint3", "uint4",
            "half", "half2", "half3", "half4",
            "float", "float2", "float3", "float4",
            "half2x2", "half3x3", "half4x4",
            "float2x2", "float3x3", "float4x4",
            "mat2", "mat3", "mat4",
        };

        private static readonly HashSet<string> s_uniformTypes = new(StringComparer.Ordinal)
        {
            "int", "int2", "int3", "int4",
            "half", "half2", "half3", "half4",
            "float", "float2", "float3", "float4",
            "half2x2", "half3x3", "half4x4",
            "float2x2", "float3x3", "float4x4",
            "mat2", "mat3", "mat4",
            "shader",
        };

        // Only deterministic value functions whose result is wholly determined by their explicit arguments are
        // accepted. In particular, derivative, sample, coordinate and stage-interface built-ins are absent.
        private static readonly HashSet<string> s_valueBuiltins = new(StringComparer.Ordinal)
        {
            "abs", "acos", "all", "any", "asin", "atan", "atan2",
            "ceil", "clamp", "cos", "cross", "degrees", "determinant", "distance", "dot",
            "equal", "exp", "exp2", "faceforward", "floor", "fract", "frexp",
            "fromLinearSrgb", "inverse", "inversesqrt", "length",
            "lessThan", "lessThanEqual", "log", "log2", "matrixCompMult", "max", "min", "mix", "mod",
            "normalize", "not", "notEqual", "pow", "premul", "radians", "reflect", "refract", "round",
            "saturate", "sign", "sin", "smoothstep", "sqrt", "step", "tan", "toLinearSrgb", "transpose",
            "trunc", "unpremul",
        };

        private static readonly HashSet<string> s_languageKeywords = new(StringComparer.Ordinal)
        {
            "break", "const", "continue", "do", "else", "false", "for", "if", "return", "true",
            "uniform", "while",
        };

        private static readonly HashSet<string> s_forbiddenIdentifiers = new(StringComparer.Ordinal)
        {
            "dFdx", "dFdy", "fwidth",
            "fragCoord", "deviceCoord", "sampleCoord", "sampleCoords",
        };

        private readonly IReadOnlyList<SkslToken> _tokens;
        private readonly Dictionary<string, SkslUniformDeclaration> _uniforms = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SymbolKind> _globals = new(StringComparer.Ordinal);
        private readonly HashSet<string> _allLocalNames = new(StringComparer.Ordinal);
        private readonly List<FunctionDeclaration> _functions = [];
        private readonly List<ExpressionRange> _globalInitializers = [];
        private int _applyCount;

        internal CurrentPixelValidator(IReadOnlyList<SkslToken> tokens)
        {
            _tokens = tokens;
        }

        internal CurrentPixelValidationResult Validate()
        {
            ParseTopLevel();
            if (_applyCount != 1)
            {
                throw ValidationError(
                    "A CurrentPixel shader must define exactly one 'half4 apply(half4 color)' entry point.");
            }

            foreach (ExpressionRange initializer in _globalInitializers)
            {
                ValidateIdentifiers(initializer.Start, initializer.End, null);
                ValidateResourceSampling(initializer.Start, initializer.End, null);
            }
            foreach (FunctionDeclaration function in _functions)
                ValidateFunction(function);

            return new CurrentPixelValidationResult(
                new ReadOnlyDictionary<string, SkslUniformDeclaration>(_uniforms),
                new HashSet<string>(_globals.Keys, StringComparer.Ordinal));
        }

        private void ParseTopLevel()
        {
            int index = 0;
            while (index < _tokens.Count)
            {
                string token = _tokens[index].Text;
                index = token switch
                {
                    "uniform" => ParseUniform(index),
                    "const" => ParseGlobalConstant(index),
                    ";" => throw ValidationError("Empty top-level declarations are not supported by CurrentPixel."),
                    _ => ParseFunction(index),
                };
            }
        }

        private int ParseUniform(int start)
        {
            int index = start + 1;
            SkipPrecision(ref index);
            string type = ReadIdentifier(ref index, "A CurrentPixel uniform requires a supported type.");
            if (!s_uniformTypes.Contains(type))
                throw ValidationError($"CurrentPixel uniform type '{type}' is not supported.");

            string name = ReadIdentifier(ref index, "A CurrentPixel uniform requires one binding name.");
            int? extent = ParseOptionalFixedArray(ref index);
            Expect(index, ";", "Each CurrentPixel uniform must use one complete declaration.");
            index++;

            if (type == "shader" && extent is not null)
                throw ValidationError("CurrentPixel shader-resource arrays are not supported.");
            ValidateDeclaredName(name, allowApply: false);
            AddGlobal(name, type == "shader" ? SymbolKind.Shader : SymbolKind.Value);
            if (!_uniforms.TryAdd(name, new SkslUniformDeclaration(type, extent)))
                throw ValidationError($"The shader declares duplicate binding '{name}'.");
            return index;
        }

        private int ParseGlobalConstant(int start)
        {
            int index = start + 1;
            SkipPrecision(ref index);
            string type = ReadIdentifier(ref index, "A CurrentPixel constant requires a value type.");
            if (!s_valueTypes.Contains(type))
                throw ValidationError($"CurrentPixel constant type '{type}' is not supported.");

            string name = ReadIdentifier(ref index, "A CurrentPixel constant requires one name.");
            _ = ParseOptionalFixedArray(ref index);
            Expect(index, "=", "A top-level CurrentPixel constant requires an initializer.");
            int expressionStart = ++index;
            int end = FindStatementEnd(index);
            if (expressionStart == end)
                throw ValidationError("A top-level CurrentPixel constant requires an initializer.");
            if (ContainsTopLevelComma(expressionStart, end))
                throw ValidationError("Each top-level CurrentPixel constant must use its own declaration.");
            if (ContainsToken(expressionStart, end, "{") || ContainsToken(expressionStart, end, "}"))
                throw ValidationError("Brace initializers are not supported by the CurrentPixel merger.");

            ValidateDeclaredName(name, allowApply: false);
            AddGlobal(name, SymbolKind.Value);
            _globalInitializers.Add(new ExpressionRange(expressionStart, end));
            return end + 1;
        }

        private int ParseFunction(int start)
        {
            int index = start;
            SkipPrecision(ref index);
            string returnType = ReadIdentifier(ref index, "CurrentPixel supports only value-returning helper functions.");
            if (!s_valueTypes.Contains(returnType))
                throw ValidationError($"CurrentPixel function return type '{returnType}' is not supported.");

            string name = ReadIdentifier(ref index, "A CurrentPixel function requires a name.");
            ValidateDeclaredName(name, allowApply: name == "apply");
            Expect(index, "(", "A CurrentPixel top-level declaration must be a complete function definition.");
            int openParameters = index;
            int closeParameters = FindMatching(openParameters, "(", ")");
            index = closeParameters + 1;
            Expect(index, "{", "CurrentPixel function prototypes and mutable global declarations are not supported.");
            int openBody = index;
            int closeBody = FindMatching(openBody, "{", "}");

            var locals = new HashSet<string>(StringComparer.Ordinal);
            List<ParameterDeclaration> parameters = ParseParameters(openParameters + 1, closeParameters, locals);
            if (name == "apply")
            {
                _applyCount++;
                if (returnType != "half4"
                    || parameters.Count != 1
                    || parameters[0] != new ParameterDeclaration("half4", "color", null))
                {
                    throw ValidationError(
                        "The CurrentPixel entry point must be exactly 'half4 apply(half4 color)'.");
                }
            }
            else if (name == "main")
            {
                throw ValidationError("CurrentPixel shaders cannot define a whole-source main entry point.");
            }

            AddGlobal(name, SymbolKind.Function);
            ParseLocalDeclarations(openBody + 1, closeBody, locals);
            _functions.Add(new FunctionDeclaration(openBody + 1, closeBody, locals));
            return closeBody + 1;
        }

        private List<ParameterDeclaration> ParseParameters(
            int start,
            int end,
            HashSet<string> locals)
        {
            var result = new List<ParameterDeclaration>();
            if (start == end)
                return result;

            int segmentStart = start;
            while (segmentStart < end)
            {
                int segmentEnd = FindTopLevelCommaOrEnd(segmentStart, end);
                int index = segmentStart;
                SkipPrecision(ref index, segmentEnd);
                string type = ReadIdentifier(
                    ref index,
                    "CurrentPixel function parameters require an unqualified value type.",
                    segmentEnd);
                if (!s_valueTypes.Contains(type))
                    throw ValidationError($"CurrentPixel function parameter type '{type}' is not supported.");
                string name = ReadIdentifier(
                    ref index,
                    "Each CurrentPixel function parameter requires one name.",
                    segmentEnd);
                int? extent = ParseOptionalFixedArray(ref index, segmentEnd);
                if (index != segmentEnd)
                    throw ValidationError("CurrentPixel function parameters cannot use qualifiers or multi-declarators.");

                AddLocal(name, locals);
                result.Add(new ParameterDeclaration(type, name, extent));
                segmentStart = segmentEnd + 1;
            }

            return result;
        }

        private void ParseLocalDeclarations(int start, int end, HashSet<string> locals)
        {
            var activeDeclarations = locals.Select(name => (Name: name, End: end)).ToList();
            int index = start;
            while (index < end)
            {
                if (!TryGetLocalDeclaration(index, start, out int typeIndex, out int nameIndex))
                {
                    index++;
                    continue;
                }

                string type = _tokens[typeIndex].Text;
                if (!s_valueTypes.Contains(type))
                    throw ValidationError($"CurrentPixel local type '{type}' is not supported.");
                string name = _tokens[nameIndex].Text;
                int cursor = nameIndex + 1;
                _ = ParseOptionalFixedArray(ref cursor, end);
                int statementEnd = FindStatementEnd(cursor, end);
                if (ContainsTopLevelComma(cursor, statementEnd))
                    throw ValidationError("Each CurrentPixel local must use its own declaration.");

                if (cursor == statementEnd || _tokens[cursor].Text != "=")
                {
                    throw ValidationError(
                        "CurrentPixel locals require a value-derived initializer and support only fixed array extents.");
                }

                ValidateDeclaredName(name, allowApply: false);
                if (_globals.ContainsKey(name) || activeDeclarations.Any(local => local.Name == name && local.End > nameIndex))
                    throw ValidationError($"CurrentPixel local '{name}' shadows another declaration.");
                int scopeEnd = end;
                for (int token = start; token < nameIndex; token++)
                {
                    if (_tokens[token].Text == "{")
                    {
                        int close = FindMatching(token, "{", "}");
                        if (close > nameIndex) scopeEnd = Math.Min(scopeEnd, close);
                    }
                    if (_tokens[token].Text == "for" && _tokens[token + 1].Text == "(")
                    {
                        int close = FindMatching(token + 1, "(", ")");
                        int loopEnd = _tokens[close + 1].Text == "{"
                            ? FindMatching(close + 1, "{", "}")
                            : FindStatementEnd(close + 1, end);
                        if (loopEnd > nameIndex) scopeEnd = Math.Min(scopeEnd, loopEnd);
                    }
                }
                activeDeclarations.Add((name, scopeEnd));
                locals.Add(name);
                _allLocalNames.Add(name);
                index = statementEnd + 1;
            }
        }

        private bool TryGetLocalDeclaration(int index, int bodyStart, out int typeIndex, out int nameIndex)
        {
            typeIndex = index;
            nameIndex = -1;
            if (!IsDeclarationStart(index, bodyStart))
                return false;

            if (_tokens[typeIndex].Text == "const")
                typeIndex++;
            if (typeIndex < _tokens.Count && s_precisionQualifiers.Contains(_tokens[typeIndex].Text))
                typeIndex++;
            if (typeIndex + 1 >= _tokens.Count
                || !_tokens[typeIndex].IsIdentifier
                || !s_valueTypes.Contains(_tokens[typeIndex].Text)
                || !_tokens[typeIndex + 1].IsIdentifier)
            {
                return false;
            }

            nameIndex = typeIndex + 1;
            return true;
        }

        private bool IsDeclarationStart(int index, int bodyStart)
        {
            if (index == bodyStart)
                return true;
            string previous = _tokens[index - 1].Text;
            if (previous is "{" or ";" or "}")
                return true;
