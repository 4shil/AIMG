using Beutl.AgentToolkit.Common;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.NodeGraph;
using Beutl.Scripting;
using Beutl.Services;
using static Beutl.AgentToolkit.Schema.SamplePatchBuilder;

namespace Beutl.AgentToolkit.Schema;

public sealed partial class SchemaGenerator
{
    public IReadOnlyList<EffectSummary> ListEffects(string? intent = null, bool includePropertyNames = true)
    {
        TypeRegistration.EnsureRegistered();
        return EnumerateFilterEffectTypes()
            .Select(type => CreateEffectSummary(type, includePropertyNames))
            .Select(summary => new { Summary = summary, Score = ScoreEffect(summary, intent) })
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Summary.Name, StringComparer.Ordinal)
            .Select(item => item.Summary)
            .ToArray();
    }

    public ShaderCompilationCheck ValidateShader(string effectType, string script)
    {
        TypeRegistration.EnsureRegistered();
        Type? type = ResolveScriptTargetType(effectType);
        if (type is null)
        {
            return new ShaderCompilationCheck(effectType, "unknown_type", $"No registered script target matches '{effectType}'.");
        }

        if (!type.IsAssignableTo(typeof(IScriptCompilable)) || Activator.CreateInstance(type) is not IScriptCompilable target)
        {
            return new ShaderCompilationCheck(type.Name, "not_script_effect", $"{type.Name} does not accept a compilable script.");
        }

        ScriptCompilationResult result = target.ValidateScript(script ?? string.Empty);
        string status = result.Status switch
        {
            ScriptCompilationStatus.Compiled => "compiled",
            ScriptCompilationStatus.Failed => "failed",
            _ => "unavailable",
        };
        return new ShaderCompilationCheck(type.Name, status, result.Error);
    }

    private Type? ResolveScriptTargetType(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        string trimmed = token.Trim();
        return EnumerateRegisteredTypes().Select(item => item.Type)
            .Where(type => type.IsAssignableTo(typeof(IScriptCompilable))
                || type.IsAssignableTo(typeof(FilterEffect)) || type.IsAssignableTo(typeof(Drawable)))
            .FirstOrDefault(type =>
                string.Equals(type.Name, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(type.FullName, trimmed, StringComparison.Ordinal)
                || string.Equals(IdentityHelper.WriteDiscriminator(type), trimmed, StringComparison.Ordinal));
    }

    private IEnumerable<Type> EnumerateFilterEffectTypes()
        => EnumerateRegisteredTypes()
            .Where(item => MatchesCategory(KnownLibraryItemFormats.FilterEffect, item.Category))
            .Select(item => item.Type)
            .Distinct();

    private EffectSummary CreateEffectSummary(Type type, bool includePropertyNames)
    {
        string discriminator = IdentityHelper.WriteDiscriminator(type);
        TypeDescriptor descriptor = CreateDescriptor(KnownLibraryItemFormats.FilterEffect, type, discriminator, includeProperties: includePropertyNames);
        EffectMetadata metadata = GetEffectMetadata(type);
        return new EffectSummary(
            type.Name,
            descriptor.Type,
            descriptor.Discriminator,
            descriptor.DisplayName,
            descriptor.Description,
            metadata.IntentTags.ToArray(),
            includePropertyNames
                ? descriptor.Properties.Select(property => property.Name).ToArray()
                : [],
            metadata.Notes.ToArray());
    }

    private static EffectMetadata GetEffectMetadata(Type type)
    {
        if (s_effectMetadata.TryGetValue(type, out EffectMetadata? metadata))
        {
            return metadata;
        }

        return new EffectMetadata(InferEffectTags(type.Name), []);
    }

    private static string[] InferEffectTags(string name)
    {
        string lower = name.ToLowerInvariant();
        List<string> tags = ["effect"];
        foreach ((string[] keywords, string[] ruleTags) in s_inferredEffectTagRules)
        {
            if (keywords.Any(keyword => lower.Contains(keyword, StringComparison.Ordinal)))
            {
                tags.AddRange(ruleTags);
            }
        }

        return tags.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static int ScoreEffect(EffectSummary summary, string? intent)
    {
        return ScoreSearch(
            intent,
            summary.IntentTags,
            [summary.Name, summary.DisplayName ?? string.Empty, summary.Description ?? string.Empty],
            summary.Notes);
    }

    private static int ScoreRecipe(EffectRecipeSummary summary, string? intent)
    {
        return ScoreSearch(
            intent,
            summary.IntentTags,
            [summary.Name, summary.Description],
