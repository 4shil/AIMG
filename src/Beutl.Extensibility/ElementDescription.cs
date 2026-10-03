using Beutl.Engine;
using Beutl.Graphics;
using Beutl.ProjectSystem;

namespace Beutl.Extensibility;

/// <summary>
/// Identifies the single source used to create an element request.
/// </summary>
public abstract record ElementSource
{
    protected ElementSource()
    {
    }

    /// <summary>
    /// Imports an image, video, or audio file.
    /// </summary>
    public sealed record File : ElementSource
    {
        public File(string fileName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
            FileName = fileName;
        }

        public string FileName { get; }
    }

    /// <summary>
    /// Creates the engine object hosted by a new element.
    /// </summary>
    public sealed record EngineObject : ElementSource
    {
        public EngineObject(Func<Beutl.Engine.EngineObject> factory)
        {
            ArgumentNullException.ThrowIfNull(factory);
            Factory = factory;
        }

        public Func<Beutl.Engine.EngineObject> Factory { get; }
    }

    /// <summary>
    /// Creates a complete element from a saved element template.
    /// </summary>
    public sealed record ElementTemplate : ElementSource
    {
        public ElementTemplate(Func<Element> factory)
        {
            ArgumentNullException.ThrowIfNull(factory);
            Factory = factory;
