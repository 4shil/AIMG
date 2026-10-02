using NuGet.Versioning;

namespace Beutl.Serialization;

/// <summary>
/// The version fields Beutl writes into root files and checks when it reads one.
/// </summary>
/// <remarks>
/// <para>
/// A root file is the file of an object in the project hierarchy: a project (<c>.bep</c>), a scene
/// (<c>.scene</c>) or an element (<c>.belm</c>). Every save writes <c>minAppVersion</c>, the oldest
/// version that can read the file, into each root file it writes: the higher of what the file recorded
/// when it was read and <see cref="Floor"/>, and in a project file at least what the other files of the
/// project require. A project file also records <c>appVersion</c>, the version of Beutl that saved it
/// last. Scene and element files do not, and one that would differ only in a higher <c>minAppVersion</c>
/// is not written, so that a newer version that saves them unchanged, also after <see cref="Floor"/> was
/// raised, leaves them byte for byte as they were. The fields belong to the file, not to the object: they
/// are not members, so an embedded or copied object carries neither.
/// </para>
/// <para>
/// One gate reads every file the serializer reads an object from, and refuses one whose
/// <c>minAppVersion</c> is above the running version with an <see cref="UnsupportedFileVersionException"/>.
/// Released builds check only the project file, so the first write to a project after <see cref="Floor"/>
/// was raised, including a write of a file-backed object outside the hierarchy, first rewrites the project
/// file's two version fields, and nothing else in it.
/// </para>
/// </remarks>
public static class FileFormat
