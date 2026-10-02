namespace Beutl.JsonDiscriminator;

internal class TypeNameTokenizer(string s)
{
    public List<Token> Tokenize()
    {
        var list = new List<Token>();
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (IsKigou(c))
            {
                switch (c)
                {
                    case '[':
                        list.Add(new(TokenType.BeginAssembly));
                        break;
                    case ']':
                        list.Add(new(TokenType.EndAssembly));
                        break;
                    case ':':
                        list.Add(new(TokenType.Colon));
                        break;
                    case '<':
