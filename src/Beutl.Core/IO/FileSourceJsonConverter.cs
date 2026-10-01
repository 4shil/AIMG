using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Serialization;

namespace Beutl.IO;

public class FileSourceJsonConverter : JsonConverter<IFileSource>
{
    public override bool CanConvert(Type typeToConvert)
    {
        return typeToConvert.IsAssignableTo(typeof(IFileSource));
    }

    public virtual IFileSource? CreateInstance(Type typeToConvert)
    {
        return typeToConvert == typeof(IFileSource)
                ? new BlobFileSource()
