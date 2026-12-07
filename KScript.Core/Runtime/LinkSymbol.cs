namespace KScript.Runtime
{
    /// <summary>
    /// <c>link</c> in a mask's symbols (<c>{ '-': link }</c>): in a graph's drawing, the character joins the two nodes
    /// at its ends with an edge, rather than being part of a node's name.
    /// </summary>
    public sealed class LinkSymbol
    {
        public static readonly LinkSymbol Instance = new LinkSymbol();

        private LinkSymbol() { }

        public override string ToString() => KScript.Syntax.Markup.MaskContract.Link;
    }
}
