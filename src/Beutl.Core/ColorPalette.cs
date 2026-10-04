using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Beutl;

/// <summary>
/// A color kept in a <see cref="ColorPalette"/>: an ARGB value and the name the user gave it, if any.
/// </summary>
/// <param name="Argb">The color as <c>0xAARRGGBB</c>.</param>
/// <param name="Name">The name the user gave the color, or <see langword="null"/>.</param>
public readonly record struct PaletteColor(uint Argb, string? Name = null);

/// <summary>
/// A named set of colors that the color pickers offer for reuse.
/// </summary>
/// <remarks>
/// A palette is immutable; each edit returns a new palette.
/// </remarks>
public sealed record ColorPalette
{
    public ColorPalette(string name, ImmutableArray<PaletteColor> colors)
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
        Colors = colors.IsDefault ? [] : colors;
    }

    public string Name { get; }

    public ImmutableArray<PaletteColor> Colors { get; }

    public bool Equals(ColorPalette? other)
    {
        return other is not null
               && Name == other.Name
               && Colors.SequenceEqual(other.Colors);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Name, Colors.Length);
    }

    public ColorPalette WithName(string name)
    {
        return new ColorPalette(name, Colors);
    }

    public ColorPalette AddColor(PaletteColor color)
    {
        return new ColorPalette(Name, Colors.Add(color));
    }

    public ColorPalette RemoveColor(int index)
    {
        return new ColorPalette(Name, Colors.RemoveAt(index));
    }

    /// <summary>
    /// Replaces the color at an index, as a rename or a change of its value does.
    /// </summary>
    public ColorPalette SetColor(int index, PaletteColor color)
    {
        return new ColorPalette(Name, Colors.SetItem(index, color));
    }

    /// <summary>
    /// Writes the palette as <c>{"Name": ..., "Colors": [{"Color": "#AARRGGBB", "Name": ...}]}</c>.
    /// </summary>
    public JsonObject ToJson()
    {
        var colors = new JsonArray();
        foreach (PaletteColor color in Colors)
        {
            var obj = new JsonObject { ["Color"] = FormatArgb(color.Argb) };
            if (!string.IsNullOrEmpty(color.Name))
            {
                obj["Name"] = color.Name;
            }

            colors.Add(obj);
        }

        return new JsonObject
        {
            ["Name"] = Name,
            ["Colors"] = colors
        };
    }

    public static JsonArray ToJson(IEnumerable<ColorPalette> palettes)
    {
        var array = new JsonArray();
        foreach (ColorPalette palette in palettes)
        {
            array.Add(palette.ToJson());
        }

        return array;
    }

    /// <summary>
    /// Reads palettes that <see cref="ToJson(IEnumerable{ColorPalette})"/> wrote. A color whose value does not
    /// read, or a member of the wrong kind, is left out rather than failing the read, so a hand-edited file
    /// loses only that part.
    /// </summary>
    public static ImmutableArray<ColorPalette> ReadList(JsonNode? node)
    {
        if (node is not JsonArray array)
        {
            return [];
        }

        ImmutableArray<ColorPalette>.Builder palettes = ImmutableArray.CreateBuilder<ColorPalette>();
