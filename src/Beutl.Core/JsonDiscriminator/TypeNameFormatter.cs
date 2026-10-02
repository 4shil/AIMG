using System.Text;

namespace Beutl.JsonDiscriminator;

internal class TypeNameFormatter(Type type)
{
    private void WriteNamespace(StringBuilder sb)
    {
        string? asmName = type.Assembly.GetName().Name;
        string? ns = type.Namespace;
        if (ns != null)
        {
            if (asmName != null)
            {
                if (ns.StartsWith(asmName))
                {
                    ns = ns.Substring(asmName.Length);
                }
            }
        }
        else
        {
            ns = "global:";
        }

        sb.Append(ns);
    }

    public string Format()
    {
        if (type.IsSZArray)
