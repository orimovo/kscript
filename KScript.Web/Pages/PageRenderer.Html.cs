using KScript.Syntax.Text;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

using KScript.Runtime;
using KScript.Syntax.Markup;

namespace KScript.Pages
{
    public static partial class PageRenderer
    {
        /// <summary>What rendering one HTML element works out from its attributes, and carries from one attribute to the next.</summary>
        private ref struct HtmlElementContext
        {
            public HtmlElementContext(PageElement el, Scope scope, StringBuilder sb, RenderState state)
            {
                El = el;
                Scope = scope;
                Sb = sb;
                State = state;
                HasBinding = el.HasAttr("bind");
                Option = el.Name == "option" && state.SelectedOptions != null;
                InputType = el.Name == "input" ? Values.ToStr(el.Attr("type")).ToLowerInvariant() : null;
                Choice = InputType is "checkbox" or "radio";
                PasskeyButton = el.HasAttr("passkey");
            }

            public PageElement El { get; }
            public Scope Scope { get; }
            public StringBuilder Sb { get; }
            public RenderState State { get; }
            public bool HasBinding { get; }
            public bool Option { get; }
            public string InputType { get; }
            public bool Choice { get; }
            public bool PasskeyButton { get; }
            /// <summary>The class names a class-if switched on, or null when the element has none.</summary>
            public string SwitchedClasses { get; set; }
            /// <summary>The value of the live state a bind attribute reads.</summary>
            public object Bound { get; set; }
            /// <summary>Whether a handler needs the page's local variables signed into the tag.</summary>
            public bool HasHandler { get; set; }
        }

        private static void RenderHtmlElement(PageElement el, Scope scope, StringBuilder sb, RenderState state)
        {
            sb.Append('<').Append(el.SourceName ?? el.Name);
            var c = new HtmlElementContext(el, scope, sb, state);
            if (c.PasskeyButton)
            {
                if (el.Name != "button" || el.HasAttr("type") && !string.Equals(el.Attr("type"), "button", StringComparison.OrdinalIgnoreCase))
                    throw new PageException("Use passkey on a <button type=\"button\"> or leave out its type.");
                if (!el.HasAttr("type")) sb.Append(" type=\"button\"");
            }
            c.SwitchedClasses = el.Attr(ClassDirective.Attribute) is string classIf ? SwitchedClasses(classIf, scope, state) : null;
            foreach (var a in el.Attributes)
            {
                if (!TryRenderDirective(ref c, a)) RenderPlainAttribute(c, a);
            }

            if (c.HasHandler)
            {
                var locals = LocalVariables(scope, state.LiveScope);
                if (locals.Count > 0) sb.Append(" data-ks-args=\"").Append(Values.HtmlEscape(PageLive.Sign(locals))).Append('"');
            }

            if ((el.HasAttr("live-loading") || el.HasAttr("live-offline") || el.HasAttr("live-dirty") || el.HasAttr("live-cloak") ||
                el.HasAttr("live-error")) &&
                !el.HasAttr("hidden")) sb.Append(" hidden");
            if (c.Option && state.SelectedOptions.Contains(OptionValue(el, scope, state))) sb.Append(" selected");
            if (el.Void) { sb.Append('>'); return; }
            sb.Append('>');
            RenderHtmlContent(c);
        }

        /// <summary>An element's children and closing tag, with a bound textarea's text and a bound select's chosen options.</summary>
        private static void RenderHtmlContent(in HtmlElementContext c)
        {
            PageElement el = c.El;
            RenderState state = c.State;
            if (el.Name == "textarea" && c.HasBinding)
            {
                c.Sb.Append(Values.HtmlEscape(Values.ToStr(c.Bound))).Append("</textarea>");
                return;
            }
            var childrenState = state;
            if (el.Name == "select" && c.HasBinding)
            {
                object bound = c.Bound;
                childrenState = state.With();
                childrenState.SelectedOptions = bound is List<object> values
                    ? values.Select(Values.ToStr).ToHashSet(StringComparer.Ordinal)
                    : bound == null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal) { Values.ToStr(bound) };
            }
            RenderNodes(el.Children, c.Scope.Child(), c.Sb, childrenState);
            c.Sb.Append("</").Append(el.SourceName ?? el.Name).Append('>');
            if (c.PasskeyButton) c.Sb.Append("<span role=\"status\" data-ks-passkey-status></span>");
        }

        /// <summary>Writes an attribute the page gives a meaning of its own (class-if, passkey, on-*, bind, live-*), or returns false for a plain one.</summary>
        private static bool TryRenderDirective(ref HtmlElementContext c, PageAttribute a) =>
            TryClassAttribute(c, a)
            || TryPasskeyAttribute(c, a)
            || TryHandlerAttribute(ref c, a)
            || TryBindAttribute(ref c, a)
            || TryVisibilityAttribute(c, a)
            || TryUploadOrSortAttribute(c, a)
            || TryDragAttribute(c, a)
            || TryLiveValueAttribute(c, a)
            || TryLiveBehaviourAttribute(c, a)
            || TryLiveFlagAttribute(c, a);

        private static bool TryClassAttribute(in HtmlElementContext c, PageAttribute a)
        {
            if (a.Name == ClassDirective.Attribute)
            {
                if (!c.El.HasAttr("class") && c.SwitchedClasses.Length > 0)
                    c.Sb.Append(" class=\"").Append(Values.HtmlEscape(c.SwitchedClasses)).Append('"');
                return true;
            }
            if (a.Name == "class" && c.SwitchedClasses != null)
            {
                string own = a.Value == null ? string.Empty : Interpolate(a.Value, c.Scope, c.State, EscapeMode.None);
                string joined = string.Join(" ", (own + " " + c.SwitchedClasses).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal));
                c.Sb.Append(' ').Append(a.SourceName ?? a.Name).Append("=\"").Append(Values.HtmlEscape(joined)).Append('"');
                return true;
            }
            return false;
        }

        private static bool TryPasskeyAttribute(in HtmlElementContext c, PageAttribute a)
        {
            if (a.Name == "passkey")
            {
                string action = Values.ToStr(AttributeValue(a, c.Scope, c.State));
                if (action is not ("login" or "register" or "signup")) throw new PageException("passkey must be login, register or signup.");
                c.Sb.Append(" data-ks-passkey=\"").Append(action).Append('"');
                return true;
            }
            if (a.Name == "passkey-redirect" && c.PasskeyButton)
            {
                c.Sb.Append(" data-ks-passkey-redirect=\"").Append(Values.HtmlEscape(Values.ToStr(AttributeValue(a, c.Scope, c.State)))).Append('"');
                return true;
            }
            return false;
        }

        /// <summary>on-click and the other handlers, and how often an on-tick handler runs.</summary>
        private static bool TryHandlerAttribute(ref HtmlElementContext c, PageAttribute a)
        {
            StringBuilder sb = c.Sb;
            RenderState state = c.State;
            if (a.Name.StartsWith("on-", StringComparison.Ordinal))
            {
                if (state.LiveScope == null || a.HandlerIndex < 0)
                    throw new PageException($"{a.Name} only works inside a <live> block, e.g. <live id=\"counter\">…</live>.");
                sb.Append(" data-ks-").Append(a.Name).Append("=\"").Append(a.HandlerIndex).Append('"');
                AppendModifiers(sb, a, c.Scope, state);
                if (state.ActionScope != null)
                {
                    var locals = LocalVariables(c.Scope, state.LiveScope);
                    string proof = PageLive.Sign(locals, HandlerScope(state.ActionScope, a));
                    if (state.Ctx.RouteProof == null) proof = FileLiveToken(proof);
                    state.VisibleActions?.Add(proof);
                    sb.Append(" data-ks-args-").Append(a.HandlerIndex).Append("=\"").Append(Values.HtmlEscape(proof)).Append('"');
                }
                else c.HasHandler = true;
                return true;
            }
            if (a.Name == "every" && c.El.HasAttr("on-tick"))
            {
                // <span on-tick="..." every="200ms">: how often the tick handler runs. A plain number is seconds.
                double ms = Duration.Seconds(TryWholeExpression(a.Value ?? string.Empty, out string everyExpr, out _) ? Eval(everyExpr, c.Scope, state) : a.Value, "every") * 1000;
                sb.Append(" data-ks-every=\"").Append(Values.ToStr(Math.Max(16, Math.Round(ms)))).Append('"');
                return true;
            }
            return false;
        }

        private static bool TryBindAttribute(ref HtmlElementContext c, PageAttribute a)
        {
            if (a.Name != "bind") return false;
            PageElement el = c.El;
            StringBuilder sb = c.Sb;
            RenderState state = c.State;
            if (state.LiveScope == null) throw new PageException("bind only works inside a <live> block.");
            BindDirective.Reading binding = BindDirective.Read(a.Value);
            if (binding.Problems.Count > 0) throw new PageException(binding.Problems[0].Message);
            string name = binding.Path;
            string[] path = name.Split('.');
            if (state.LockedFields?.Contains(path[0]) == true)
                throw new PageException($"State ${name} is locked. A browser input cannot bind to it.");
            if (state.BoundFields != null) state.BoundFields[name] = true;
            bool found = TryBinding(state.LiveScope, path, out object bound, out _);
            c.Bound = bound;
            if (!found)
                throw new PageException($"bind=\"{name}\": ${name} is not defined. Declare ${path[0]} as live state and define its bound fields.");
            sb.Append(" data-ks-bind=\"").Append(Values.HtmlEscape(name)).Append('"');
            if (c.InputType == "checkbox")
            {
                if (Values.Truthy(bound)) sb.Append(" checked");
            }
            else if (c.InputType == "radio")
            {
                if (bound != null && Values.ToStr(bound) == InputChoiceValue(el, c.Scope, state)) sb.Append(" checked");
            }
            else if (el.Name != "textarea" && el.Name != "select")
            {
                sb.Append(" value=\"").Append(Values.HtmlEscape(Values.ToStr(bound))).Append('"');
            }
            if (!el.HasAttr("name")) sb.Append(" name=\"").Append(Values.HtmlEscape(name)).Append('"');
            if (binding.Word("on") is string on) sb.Append(" data-ks-bind-on=\"").Append(on).Append('"');
            if (binding.Get("debounce") is KScript.Syntax.ExprNode debounce)
            {
                double wait = Duration.Seconds(Eval(a.Value.Substring(debounce.Span.Start, debounce.Span.Length), c.Scope, state), "debounce") * 1000;
                sb.Append(" data-ks-bind-debounce=\"").Append(Values.ToStr(Math.Max(0, Math.Round(wait)))).Append('"');
            }
            return true;
        }

        /// <summary>@show and live-disable: attributes that hide or disable the tag while a condition holds.</summary>
        private static bool TryVisibilityAttribute(in HtmlElementContext c, PageAttribute a)
        {
            if (a.Name == "show")
            {
                // @show($open): the tag stays in the page, hidden while the value is false.
                if (!Values.Truthy(Eval(a.Value ?? "false", c.Scope, c.State)) && !c.El.HasAttr("hidden")) c.Sb.Append(" hidden");
                return true;
            }
            if (a.Name == "live-disable" && !string.IsNullOrWhiteSpace(a.Value))
            {
                // @live-disable(while: $saving): disabled while the condition holds, as well as while an action runs.
                if (c.State.LiveScope == null) throw new PageException("live-disable only works inside a <live> block.");
                (KScript.Syntax.Text.TextSpan? condition, string problem) = LiveAttributes.DisableCondition(a.Value);
                if (problem != null) throw new PageException(problem);
                c.Sb.Append(" data-ks-live-disable");
                if (condition is { } span && Values.Truthy(Eval(a.Value.Substring(span.Start, span.Length), c.Scope, c.State)) && !c.El.HasAttr("disabled")) c.Sb.Append(" disabled");
                return true;
            }
            return false;
        }

        private static bool TryUploadOrSortAttribute(in HtmlElementContext c, PageAttribute a)
        {
            if (LiveAttributes.Retired.TryGetValue(a.Name, out string retired)) throw new PageException(retired);
            RenderState state = c.State;
            PageElement el = c.El;
            if (a.Name == "live-upload")
            {
                if (state.LiveScope == null || c.InputType != "file" || el.Attr("name") is not string field)
                    throw new PageException("Use live-upload on a named file input inside a <live> block.");
                state.UploadFields?.Add(Interpolate(field, c.Scope, state, EscapeMode.None));
                c.Sb.Append(" data-ks-live-upload");
                return true;
            }
            if (a.Name == "sort-item")
            {
                if (state.LiveScope == null) throw new PageException("sort-item only works inside a <live> block.");
                string key = Values.ToStr(AttributeValue(a, c.Scope, state));
                if (string.IsNullOrEmpty(key)) throw new PageException("sort-item needs a nonempty item key.");
                c.Sb.Append(" data-ks-sort-item=\"").Append(Values.HtmlEscape(key)).Append('"');
                if (!el.HasAttr("draggable")) c.Sb.Append(" draggable=\"true\"");
                if (!el.HasAttr("tabindex")) c.Sb.Append(" tabindex=\"0\"");
                return true;
            }
            return false;
        }

        /// <summary>@drag, @drop-files and @drop-class.</summary>
        private static bool TryDragAttribute(in HtmlElementContext c, PageAttribute a)
        {
            RenderState state = c.State;
            if (a.Name == DragDirective.Attribute)
            {
                if (state.LiveScope == null) throw new PageException("@drag only works in a live component or a <live> block.");
                c.Sb.Append(" data-ks-drag=\"").Append(Values.HtmlEscape(DragOptions(a, c.Scope, state))).Append('"');
                return true;
            }
            if (a.Name is "drop-files" or "drop-class")
            {
                if (state.LiveScope == null) throw new PageException($"@{a.Name} only works in a live component or a <live> block.");
                string names = Values.ToStr(AttributeValue(a, c.Scope, state)).Trim();
                if (names.Length == 0) throw new PageException(a.Name == "drop-files"
                    ? "@drop-files needs the name of a live-upload input inside the element, such as @drop-files('upload')."
                    : "@drop-class needs a class, such as @drop-class('file-over').");
                if (a.Name == "drop-class" && names.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(n => !ClassDirective.IsClassName(n)) is string bad)
                    throw new PageException($"@drop-class: {bad} isn't a class name.");
                c.Sb.Append(" data-ks-").Append(a.Name).Append("=\"").Append(Values.HtmlEscape(names)).Append('"');
                return true;
            }
            return false;
        }

        /// <summary>live-stream, live-portal, live-action and live-client: each carries a value the tag must have.</summary>
        private static bool TryLiveValueAttribute(in HtmlElementContext c, PageAttribute a)
        {
            if (a.Name is not ("live-stream" or "live-portal" or "live-action" or "live-client")) return false;
            RenderState state = c.State;
            if (state.LiveScope == null) throw new PageException($"{a.Name} only works inside a <live> block.");
            if (a.Name == "live-portal" && c.El.Name != "template")
                throw new PageException("Use live-portal on a <template>.");
            if (a.Name == "live-action" && !c.El.HasAttr("on-action"))
                throw new PageException("A live-action name needs an on-action handler.");
            string directiveValue = Values.ToStr(AttributeValue(a, c.Scope, state));
            if (string.IsNullOrWhiteSpace(directiveValue)) throw new PageException($"{a.Name} needs a value.");
            if (a.Name == "live-stream") state.StreamTargets?.Add(directiveValue);
            c.Sb.Append(" data-ks-").Append(a.Name).Append("=\"").Append(Values.HtmlEscape(directiveValue)).Append('"');
            return true;
        }

        /// <summary>@focus, @autogrow and the pending directive.</summary>
        private static bool TryLiveBehaviourAttribute(in HtmlElementContext c, PageAttribute a)
        {
            if (a.Name is not ("focus" or "autogrow" or PendingDirective.Attribute)) return false;
            if (c.State.LiveScope == null) throw new PageException($"@{a.Name} only works in a live component or a <live> block.");
            if (a.Name == "focus")
            {
                if (FocusCondition(a, c.Scope, c.State)) c.Sb.Append(" data-ks-focus");
            }
            else if (a.Name == "autogrow")
            {
                if (c.El.Name != "textarea") throw new PageException("Use @autogrow() on a textarea.");
                c.Sb.Append(" data-ks-autogrow");
            }
            else AppendPending(a, c.Scope, c.Sb, c.State);
            return true;
        }

        /// <summary>The live-* attributes that are written as data-ks-* flags.</summary>
        private static bool TryLiveFlagAttribute(in HtmlElementContext c, PageAttribute a)
        {
            RenderState state = c.State;
            if (a.Name.StartsWith("live-use-", StringComparison.Ordinal) && state.LiveScope == null)
                throw new PageException($"{a.Name} needs a live component or a <live> block.");
            if (a.Name is not ("live-loading" or "live-offline" or "live-disable" or "live-key" or "live-replace"
                or "live-dirty" or "live-cloak" or "live-ignore" or "live-error")) return false;
            if (state.LiveScope == null) throw new PageException($"{a.Name} only works inside a <live> block.");
            c.Sb.Append(" data-ks-").Append(a.Name);
            if (a.Name is "live-key" || a.Name == "live-dirty" && a.Value != null)
                c.Sb.Append("=\"").Append(Values.HtmlEscape(Values.ToStr(AttributeValue(a, c.Scope, state)))).Append('"');
            return true;
        }

        /// <summary>An ordinary attribute: written as it is, a whole expression worked out, or its text interpolated.</summary>
        private static void RenderPlainAttribute(in HtmlElementContext c, PageAttribute a)
        {
            StringBuilder sb = c.Sb;
            Scope scope = c.Scope;
            RenderState state = c.State;
            bool hasBinding = c.HasBinding;
            if (c.Option && a.Name == "selected" || hasBinding && c.Choice && a.Name == "checked" ||
                hasBinding && c.InputType != null && !c.Choice && a.Name == "value") return;
            if (a.Value == null) { sb.Append(' ').Append(a.SourceName ?? a.Name); return; }

            // A value in an attribute the browser runs (onclick, srcdoc) could break out into code, however it is escaped.
            if (a.Value.IndexOf('{') >= 0 && AttributeSafety.IsCodeAttribute(a.SourceName ?? a.Name))
                throw AttributeSafety.CodeAttributeError(a.SourceName ?? a.Name);
            bool urlFromValue = AttributeSafety.IsUrlAttribute(a.SourceName ?? a.Name) && AttributeSafety.ValueStartsUrl(a.Value);
            bool style = string.Equals(a.SourceName ?? a.Name, "style", StringComparison.OrdinalIgnoreCase);

            if (TryWholeExpression(a.Value, out string expr, out bool raw))
            {
                RenderExpressionAttribute(c, a, expr, raw, urlFromValue, style);
                return;
            }

            // A value between the page's own CSS (color: { $colour }) can't end the declaration and start its own,
            // or load anything: one that tries is left out.
            string value = style
                ? state.Ctx.Runtime.Interpolate(a.Value, scope, state.Module, part => AttributeSafety.IsSafeCssValue(part) ? Values.HtmlEscape(part) : string.Empty)
                : Interpolate(a.Value, scope, state, EscapeMode.Html);
            if (urlFromValue) value = AttributeSafety.SafeUrl(value);
            sb.Append(' ').Append(a.SourceName ?? a.Name).Append("=\"").Append(value.Replace("\"", "&quot;")).Append('"');
        }

        /// <summary>An attribute whose value is one expression: left out when it is false or null, bare when true, else its text.</summary>
        private static void RenderExpressionAttribute(in HtmlElementContext c, PageAttribute a, string expr, bool raw, bool urlFromValue, bool style)
        {
            StringBuilder sb = c.Sb;
            object v = Eval(expr, c.Scope, c.State);
            if (v == null || v is bool b && !b) return;
            if (v is bool) { sb.Append(' ').Append(a.SourceName ?? a.Name); return; }
            string s = Values.ToStr(v);
            // {! } is the page's word that the value is safe as written, addresses included.
            if (urlFromValue && !raw) s = AttributeSafety.SafeUrl(s);
            // A style worked out whole is the page's own CSS, but it still can't load or run anything; {! } can.
            if (style && !raw && AttributeSafety.LoadsSomething(s)) return;
            sb.Append(' ').Append(a.SourceName ?? a.Name).Append("=\"").Append(raw ? s.Replace("\"", "&quot;") : Values.HtmlEscape(s)).Append('"');
        }

        /// <summary>The binding with options (@bind($age, as: int)) of a control in a live block's template, or null.</summary>
        private static BindDirective.Reading BindingOf(PageElement block, string path)
        {
            foreach (PageElement element in Descendants(block))
            {
                if (element.Attr("bind") is not string text || !text.Contains(',')) continue;
                BindDirective.Reading reading = BindDirective.Read(text);
                if (reading.Path == path) return reading;
            }
            return null;
        }

        private static IEnumerable<PageElement> Descendants(PageElement element)
        {
            foreach (PageElement child in element.Children.OfType<PageElement>())
            {
                yield return child;
                foreach (PageElement below in Descendants(child)) yield return below;
            }
        }

        /// <summary>
        /// A handler's modifiers (confirm:, key:, prevent:, debounce:, throttle:, once:) as data-ks-mods-click for the
        /// browser to apply; disable: is the block's own data-ks-live-disable.
        /// </summary>
        private static void AppendModifiers(StringBuilder sb, PageAttribute a, Scope scope, RenderState state)
        {
            string handler = a.Value ?? string.Empty;
            if (!HandlerShorthands.IsShorthand(handler)) return;
            HandlerShorthands.Reading reading = HandlerShorthands.Read(handler);
            if (reading.Modifiers.Count == 0) return;
            var mods = new ScriptMap(StringComparer.Ordinal);
            foreach ((HandlerShorthands.Modifier modifier, KScript.Syntax.ArgumentNode argument) in reading.Modifiers)
            {
                string valueText = handler.Substring(argument.Value.Span.Start, argument.Value.Span.Length);
                switch (modifier.Value)
                {
                    case HandlerShorthands.ModifierValue.Keys:
                        (string key, IReadOnlyList<string> with) = HandlerShorthands.Keys(argument.Value);
                        mods["key"] = key;
                        mods["with"] = with.Cast<object>().ToList();
                        break;
                    case HandlerShorthands.ModifierValue.Duration:
                        mods[modifier.Name] = Math.Max(0, Math.Round(Duration.Seconds(Eval(valueText, scope, state), modifier.Name) * 1000));
                        break;
                    case HandlerShorthands.ModifierValue.Flag:
                        if (argument.Value is KScript.Syntax.LiteralNode { Value: "true" }) mods[modifier.Name] = true;
                        break;
                    default:
                        mods[modifier.Name] = Values.ToStr(Eval(valueText, scope, state));
                        break;
                }
            }
            if (mods.Remove("disable")) sb.Append(" data-ks-live-disable");
            if (mods.Count > 0)
                sb.Append(" data-ks-mods-").Append(a.Name["on-".Length..]).Append("=\"").Append(Values.HtmlEscape(Values.ToJson(mods))).Append('"');
        }

        /// <summary>
        /// The classes a <c>@class(...)</c> directive switches on: each entry's class (or list of classes) whose
        /// condition is true, or whose conditions are all true when the condition is a list.
        /// </summary>
        private static string SwitchedClasses(string directive, Scope scope, RenderState state)
        {
            ClassDirective.Reading reading = ClassDirective.Read(directive);
            if (reading.Problems.Count > 0) throw new PageException("@class: " + reading.Problems[0].Message);
            var classes = new List<string>();
            foreach (ClassDirective.Entry entry in reading.Entries)
            {
                string conditionText = directive.Substring(entry.Condition.Start, entry.Condition.Length);
                object condition = Eval(conditionText, scope, state);
                IEnumerable<object> conditions = condition is List<object> all ? all : new[] { condition };
                if (conditions.Any(c => c is not bool))
                    throw new PageException($"@class: {conditionText} must be true or false (or a list of them), and it is {Values.Describe(condition)}.");
                if (!conditions.All(c => (bool)c)) continue;
                if (entry.ClassName != null)
                {
                    classes.Add(entry.ClassName);
                    continue;
                }
                object named = Eval(directive.Substring(entry.Classes.Start, entry.Classes.Length), scope, state);
                foreach (object name in named is List<object> list ? list : new List<object> { named })
                {
                    if (name is not string className || !ClassDirective.IsClassName(className))
                        throw new PageException($"@class: {Values.ToStr(name)} isn't a class name.");
                    classes.Add(className);
                }
            }
            return string.Join(" ", classes.Distinct(StringComparer.Ordinal));
        }

        /// <summary>
        /// <c>@focus()</c> focuses the element when it appears; <c>@focus($cond)</c> while the condition is true. The
        /// HTML spelling takes <c>focus</c> or <c>focus="{$cond}"</c>.
        /// </summary>
        private static bool FocusCondition(PageAttribute a, Scope scope, RenderState state)
        {
            if (a.Value == null || a.Value.Trim().Length == 0) return true;
            string text = TryWholeExpression(a.Value, out string whole, out _) ? whole : a.Value;
            object value = Eval(text, scope, state);
            if (value is not bool on) throw new PageException($"@focus: {text.Trim()} must be true or false, and it is {Values.Describe(value)}.");
            return on;
        }

        /// <summary>
        /// <c>@pending('crumple', for: 'delete')</c>: the classes, and the numbers of the block's handlers that run the
        /// named methods, which the browser matches against the action it sends.
        /// </summary>
        private static void AppendPending(PageAttribute a, Scope scope, StringBuilder sb, RenderState state)
        {
            string text = a.Value ?? string.Empty;
            if (TryWholeExpression(text, out string whole, out _)) text = whole;
            PendingDirective.Reading reading = PendingDirective.Read(text);
            if (reading.Problems.Count > 0) throw new PageException("@pending: " + reading.Problems[0].Message);
            TextSpan classSpan = reading.Classes.Value;
            object named = Eval(text.Substring(classSpan.Start, classSpan.Length), scope, state);
            var classes = new List<string>();
            foreach (object name in named is List<object> list ? list : new List<object> { named })
            {
                if (name is not string className || !ClassDirective.IsClassName(className))
                    throw new PageException($"@pending: {Values.ToStr(name)} isn't a class name.");
                classes.Add(className);
            }
            sb.Append(" data-ks-pending=\"").Append(Values.HtmlEscape(string.Join(" ", classes.Distinct(StringComparer.Ordinal)))).Append('"');
            if (reading.For is not TextSpan forSpan) return;
            object methods = Eval(text.Substring(forSpan.Start, forSpan.Length), scope, state);
            var handlers = new List<int>();
            foreach (object method in methods is List<object> names ? names : new List<object> { methods })
            {
                if (method is not string methodName || methodName.Length == 0)
                    throw new PageException($"@pending: for: takes a method name, such as for: 'delete', and {Values.Describe(method)} isn't one.");
                var calling = (state.Handlers ?? new List<PageAttribute>()).Where(h => PendingDirective.HandlerCalls(h.Value, methodName)).ToList();
                if (calling.Count == 0)
                    throw new PageException($"@pending: no handler in this component runs {methodName}. Call it from a handler, such as @on-click(${methodName}).");
                handlers.AddRange(calling.Select(h => h.HandlerIndex));
            }
            sb.Append(" data-ks-pending-for=\"").Append(string.Join(" ", handlers.Distinct())).Append('"');
        }

        /// <summary><c>@drag(front, copy, value: $c)</c>: the options as JSON for the browser runtime.</summary>
        private static string DragOptions(PageAttribute a, Scope scope, RenderState state)
        {
            string text = a.Value ?? string.Empty;
            if (TryWholeExpression(text, out string whole, out _)) text = whole;
            DragDirective.Reading reading = DragDirective.Read(text);
            if (reading.Problems.Count > 0) throw new PageException("@drag: " + reading.Problems[0].Message);
            var options = new ScriptMap();
            foreach ((DragDirective.Option option, KScript.Syntax.ArgumentNode argument) in reading.Values)
            {
                string expression = text.Substring(argument.Value.Span.Start, argument.Value.Span.Length);
                object value = argument.Flag ? argument.Value is KScript.Syntax.LiteralNode { Value: "true" } : Eval(expression, scope, state);
                bool fits = option.Type switch
                {
                    KScript.Metadata.KType.Bool => value is bool,
                    KScript.Metadata.KType.Number => value is not (string or bool or null) && Values.TryNumber(value, out _),
                    KScript.Metadata.KType.String => value is string,
                    _ => true,
                };
                if (!fits) throw new PageException($"@drag: {option.Name}: takes a {option.Type}, and {expression.Trim()} is {Values.Describe(value)}.");
                if (option.Name == "ghost" && ((string)value).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(n => !ClassDirective.IsClassName(n)) is string bad)
                    throw new PageException($"@drag: ghost: {bad} isn't a class name.");
                options[option.Name] = option.Name == "value" ? Values.ToStr(value) : value;
            }
            return Values.ToJson(options);
        }

        private static string InputChoiceValue(PageElement element, Scope scope, RenderState state) =>
            element.Attr("value") is string value ? Interpolate(value, scope, state, EscapeMode.None) : "on";

        private static string OptionValue(PageElement element, Scope scope, RenderState state) =>
            element.Attr("value") is string value ? Interpolate(value, scope, state, EscapeMode.None) :
                string.Join(" ", string.Concat(element.Children.OfType<PageText>().Select(text =>
                    Interpolate(text.Text, scope, state, EscapeMode.None))).Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

        private static bool TryBinding(Scope scope, string[] path, out object value, out ScriptMap owner)
        {
            owner = null;
            value = null;
            if (!scope.HasOwn(path[0]) || !scope.TryGet(path[0], out value)) return false;
            for (int i = 1; i < path.Length; i++)
            {
                owner = Values.Unwrap(value) as ScriptMap;
                if (owner == null || !owner.TryGetValue(path[i], out value)) return false;
            }
            return true;
        }

        /// <summary>Attribute values for layouts, includes and components: a whole <c>{expr}</c> passes the value itself.</summary>
        private static object AttributeValue(PageAttribute a, Scope scope, RenderState state)
        {
            if (a.Value == null) return true;
            if (TryWholeExpression(a.Value, out string expr, out _)) return Eval(expr, scope, state);
            return Interpolate(a.Value, scope, state, EscapeMode.None);
        }

        /// <summary>True when the text is exactly one <c>{ expression }</c> (or <c>{! expression }</c>).</summary>
        private static bool TryWholeExpression(string text, out string expr, out bool raw)
        {
            expr = null;
            raw = false;
            string t = text.Trim();
            if (t.Length < 3 || t[0] != '{' || t[1] == '{') return false;
            int end = FindClose(t, 1);
            if (end != t.Length - 1) return false;
            expr = t.Substring(1, end - 1);
            if (expr.StartsWith("!", StringComparison.Ordinal) && !expr.StartsWith("!=", StringComparison.Ordinal)) { raw = true; expr = expr.Substring(1); }
            return expr.Trim().Length > 0;
        }
    }
}
