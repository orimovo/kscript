using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using KScript.Runtime;

namespace KScript.Pages
{
    public static partial class PageRenderer
    {
        /// <summary>
        /// A piece of a template made only of plain HTML (tags with fixed attributes) and text, worked out once into
        /// fixed strings and the texts between them that hold <c>{ }</c>. Kyle's scaffold idea: a request fills in the
        /// texts and copies the rest, instead of walking every tag and attribute again. Anything else (a KScript
        /// element, a component, a directive, an attribute with a value worked out, a live block) has no plan and is
        /// drawn the usual way.
        /// </summary>
        internal sealed class PagePlan
        {
            /// <summary>Fixed HTML (a string) or a text to fill in (a <see cref="PageText"/>), in order.</summary>
            public readonly List<object> Parts = new List<object>();

            /// <summary>True when every part is fixed: the whole plan is one string.</summary>
            public bool Fixed => Parts.Count == 1 && Parts[0] is string || Parts.Count == 0;

            private readonly StringBuilder pending = new StringBuilder();

            internal void Literal(string text) => pending.Append(text);

            internal void Fill(PageText text)
            {
                Flush();
                Parts.Add(text);
            }

            internal PagePlan Done()
            {
                Flush();
                return this;
            }

            private void Flush()
            {
                if (pending.Length == 0) return;
                Parts.Add(pending.ToString());
                pending.Clear();
            }

            // The plan as a row of a loop over $name (see RowFor), and the name it was made for.
            private object row;
            private string rowName;

            /// <summary>
            /// This plan as the body of a loop over <paramref name="name"/> when every text in it reads only the item
            /// (<c>{ $item }</c>) or one of its fields (<c>{ $item.name }</c>): fixed strings and <see cref="RowField"/>s,
            /// filled from each item with no scope and no evaluating. Null when any text needs more.
            /// </summary>
            internal Row RowFor(string name, PageRuntime runtime, Module module)
            {
                if (rowName == name && row != null) return row as Row;
                var parts = new List<object>();
                var text = new StringBuilder();
                bool fits = true;
                foreach (object part in Parts)
                {
                    if (part is string html)
                    {
                        text.Append(html);
                        continue;
                    }
                    var pageText = (PageText)part;
                    if (pageText.Prepared is not PageRuntime.PreparedText prepared)
                    {
                        try
                        {
                            pageText.Prepared = prepared = runtime.Prepare(pageText.Text, module);
                        }
                        catch (PageException)
                        {
                            fits = false;
                            break;
                        }
                    }
                    foreach (KScript.Syntax.TemplateSegment segment in prepared.Template.Segments)
                    {
                        if (segment.Kind == KScript.Syntax.TemplateSegmentKind.Text)
                        {
                            text.Append(segment.Text);
                            continue;
                        }
                        string field = segment.Node switch
                        {
                            KScript.Syntax.VariableNode v when v.Name == name => string.Empty,
                            KScript.Syntax.MemberNode { Target: KScript.Syntax.VariableNode v, NullSafe: false } m when v.Name == name && m.Name.Length > 0 => m.Name,
                            _ => null,
                        };
                        if (field == null)
                        {
                            fits = false;
                            break;
                        }
                        if (text.Length > 0) parts.Add(text.ToString());
                        text.Clear();
                        parts.Add(new RowField(field.Length == 0 ? null : string.Intern(field), segment.Kind != KScript.Syntax.TemplateSegmentKind.RawInterpolation));
                    }
                    if (!fits) break;
                }
                if (text.Length > 0) parts.Add(text.ToString());
                rowName = name;
                row = fits ? new Row(parts) : NoRow;
                return row as Row;
            }
        }

        private static readonly object NoRow = new object();

        /// <summary>A loop item (<see cref="Field"/> null) or one of its fields, written into a row (see <see cref="PagePlan.RowFor"/>).</summary>
        internal sealed record RowField(string Field, bool Html);

        /// <summary>
        /// A row of a loop (see <see cref="PagePlan.RowFor"/>) laid out for writing: the fixed text before each field
        /// and after the last, and each field's name (null for the item itself) and whether it is escaped.
        /// </summary>
        internal sealed class Row
        {
            public readonly string[] Texts;
            public readonly string[] Fields;
            public readonly bool[] Html;
            // The steps reading the row counts: one for each { }, and one more for each field read.
            public readonly int Steps;

            public Row(List<object> parts)
            {
                var texts = new List<string>();
                var fields = new List<RowField>();
                string pending = string.Empty;
                foreach (object part in parts)
                {
                    if (part is string html)
                    {
                        pending += html;
                        continue;
                    }
                    texts.Add(pending);
                    pending = string.Empty;
                    fields.Add((RowField)part);
                }
                texts.Add(pending);
                Texts = texts.ToArray();
                Fields = fields.Select(f => f.Field).ToArray();
                Html = fields.Select(f => f.Html).ToArray();
                Steps = fields.Count + fields.Count(f => f.Field != null);
            }
        }

        /// <summary>
        /// Writes one row of a loop from <paramref name="row"/> (see <see cref="PagePlan.RowFor"/>) for a plain map item,
        /// counting the steps reading it would. The same text as rendering the plan with the item in scope.
        /// </summary>
        private static void RenderRow(Row row, ScriptMap item, StringBuilder sb, Interpreter interpreter)
        {
            interpreter.Step(row.Steps);
            string[] texts = row.Texts, fields = row.Fields;
            bool[] html = row.Html;
            if (texts[0].Length > 0) sb.Append(texts[0]);
            for (int i = 0; i < fields.Length; i++)
            {
                string field = fields[i];
                object value = field == null ? item : item.TryGetValue(field, out object found) ? found : null;
                Values.AppendText(sb, value, html[i]);
                if (texts[i + 1].Length > 0) sb.Append(texts[i + 1]);
            }
        }

        /// <summary>No plan: kept on an element so it is worked out only once.</summary>
        private static readonly PagePlan NoPlan = new PagePlan();

        /// <summary>The plan for <paramref name="el"/> and everything in it, or null when it isn't all plain HTML.</summary>
        private static PagePlan PlanFor(PageElement el)
        {
            object known = el.Plan;
            if (known == null)
            {
                var plan = new PagePlan();
                known = AddPlain(el, plan) ? plan.Done() : NoPlan;
                el.Plan = known;
            }
            return ReferenceEquals(known, NoPlan) ? null : (PagePlan)known;
        }

        /// <summary>The plan for a list of nodes (a loop's body), or null; kept on <paramref name="owner"/>.</summary>
        private static PagePlan PlanForChildren(PageElement owner)
        {
            object known = owner.ChildrenPlan;
            if (known == null)
            {
                var plan = new PagePlan();
                bool plain = true;
                foreach (PageNode child in owner.Children)
                {
                    if (!AddPlain(child, plan))
                    {
                        plain = false;
                        break;
                    }
                }
                known = plain ? plan.Done() : NoPlan;
                owner.ChildrenPlan = known;
            }
            return ReferenceEquals(known, NoPlan) ? null : (PagePlan)known;
        }

        private static bool AddPlain(PageNode node, PagePlan plan)
        {
            if (node is PageText text)
            {
                if (text.Raw || text.Text.IndexOf('{') < 0 && text.Text.IndexOf('}') < 0) plan.Literal(text.Text);
                else plan.Fill(text);
                return true;
            }
            var el = (PageElement)node;
            if (!PlainTag(el)) return false;
            string name = el.SourceName ?? el.Name;
            plan.Literal("<");
            plan.Literal(name);
            foreach (PageAttribute a in el.Attributes)
            {
                string attribute = a.SourceName ?? a.Name;
                if (a.Value == null)
                {
                    plan.Literal(" " + attribute);
                    continue;
                }
                // As RenderHtmlElement writes a fixed value: an address that starts the value is made safe.
                string value = AttributeSafety.IsUrlAttribute(attribute) && AttributeSafety.ValueStartsUrl(a.Value) ? AttributeSafety.SafeUrl(a.Value) : a.Value;
                plan.Literal(" " + attribute + "=\"" + value.Replace("\"", "&quot;") + "\"");
            }
            plan.Literal(">");
            if (el.Void) return true;
            foreach (PageNode child in el.Children)
            {
                if (!AddPlain(child, plan)) return false;
            }
            plan.Literal("</" + name + ">");
            return true;
        }

        /// <summary>
        /// An HTML tag RenderHtmlElement would write as it is: a known HTML name with no special behaviour, and only
        /// fixed attributes of ordinary names. Anything the renderer gives a meaning (on-*, live-*, bind, show,
        /// class-if, passkey and the rest) or works out (a value with { }) is not plain.
        /// </summary>
        private static bool PlainTag(PageElement el)
        {
            if (el.Name.Contains('-') || !PageElementNames.Html.Contains(el.Name) || PageElementNames.KScript.Contains(el.Name)) return false;
            if (el.Name is "option" or "select" or "textarea" or "input" or "form" or "template" or "button" or "script" or "style"
                // The ones RenderElement gives a meaning of its own before it gets to HTML.
                or "let" or "set" or "do" or "while" or "match" or "case" or "default" or "import" or "live" or "state" or "placeholder"
                or "layout" or "prop" or "slot" or "include" or "markdown" or "respond" or "redirect" or "if" or "elif" or "else" or "for")
                return false;
            foreach (PageAttribute a in el.Attributes)
            {
                if (a.IsDirective || a.HandlerIndex >= 0 || !PlainAttributes.Contains(a.Name) && !a.Name.StartsWith("aria-", StringComparison.Ordinal)
                    && !(a.Name.StartsWith("data-", StringComparison.Ordinal) && !a.Name.StartsWith("data-ks", StringComparison.Ordinal)))
                    return false;
                if (a.Value != null && (a.Value.IndexOf('{') >= 0 || a.Value.IndexOf('}') >= 0)) return false;
            }
            return true;
        }

        /// <summary>Attributes with no meaning to the renderer, written as they are.</summary>
        private static readonly HashSet<string> PlainAttributes = new HashSet<string>(StringComparer.Ordinal)
        {
            "id", "class", "title", "lang", "dir", "href", "src", "alt", "rel", "target", "width", "height", "charset", "content",
            "name", "role", "tabindex", "colspan", "rowspan", "scope", "headers", "datetime", "cite", "loading", "decoding",
            "srcset", "sizes", "media", "type", "hreflang", "download", "translate", "spellcheck", "draggable", "accesskey",
            "start", "reversed", "span", "abbr", "summary", "open", "itemprop", "itemscope", "itemtype", "property", "http-equiv",
            "viewbox", "xmlns", "fill", "stroke", "d", "x", "y", "cx", "cy", "r", "points", "transform", "style",
        };

        /// <summary>Draws a plan: copies its fixed HTML and fills in its texts as RenderNodes would.</summary>
        private static void RenderPlan(PagePlan plan, Scope scope, StringBuilder sb, RenderState state, string loopName = null, object loopItem = null)
        {
            foreach (object part in plan.Parts)
            {
                if (part is string html)
                {
                    sb.Append(html);
                    continue;
                }
                var text = (PageText)part;
                try
                {
                    PageRuntime runtime = state.Ctx.Runtime;
                    if (text.Prepared is not PageRuntime.PreparedText prepared) text.Prepared = prepared = runtime.Prepare(text.Text, state.Module);
                    runtime.FillInto(sb, prepared, scope, state.Module, Values.HtmlEscaper, loopName, loopItem);
                }
                catch (PageException ex)
                {
                    ex.Location ??= $"{state.File}:{text.Line}";
                    throw;
                }
                catch (KScriptException ex)
                {
                    throw new PageException(ex.Message, ex) { Location = $"{state.File}:{text.Line}" };
                }
            }
        }
    }
}
