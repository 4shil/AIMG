using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics3D.Meshes;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Graphics3D.Models;

/// <summary>
/// A mesh loaded from a 3D model file.
/// </summary>
[Display(Name = nameof(GraphicsStrings.ModelMesh), ResourceType = typeof(GraphicsStrings))]
public sealed partial class ModelMesh : Mesh
{
    internal Guid SourceChildId { get; set; }
    internal int SourceMeshIndex { get; set; } = -1;
    // The mesh by the names of its nodes, which stay when a file lists its meshes in another order.
    internal string? SourceNode { get; set; }
    // The vertices are in the space of the object. Otherwise the transforms of the file are baked into them, as in
    // projects saved before the nodes were imported.
    internal bool IsLocal { get; set; }
