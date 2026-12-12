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
        /// <summary>What rendering one &lt;live&gt; block works out, and carries from one step to the next.</summary>
        private sealed class LiveBlock
        {
            public PageElement El;
            public Scope Scope;
            public StringBuilder Sb;
            public RenderState State;
            public PageContext Ctx;
            public string InferredId;
            public IReadOnlySet<string> ClassFields;
            public int Depth;
            public string Id;
            public string Proof;
            public bool FileComponent;
            public string ActionScope;
            public string LoadMode;
            public ScriptMap BoundFields;
            public ScriptMap PreviouslyBound;
            public List<PageAttribute> Handlers;
            public Scope LiveScope;
            /// <summary>Whether the browser's request is for this very block.</summary>
            public bool Target;
            public bool ExpectedParents;
            public ScriptMap Restored;
            public bool Waiting;
            public Record Instance;
            public Record Initial;
            public List<string> StateNames;
            public Dictionary<string, string> QueryNames;
            public Dictionary<string, string> SessionNames;
            public HashSet<string> Locked;
        }

        /// <summary>
        /// A &lt;live&gt; block is re-rendered on the server when its handlers run in the browser.
        /// Its &lt;state&gt; travels with the page, signed, so the server keeps nothing between requests.
        /// </summary>
        private static void RenderLive(PageElement el, Scope scope, StringBuilder sb, RenderState state, string inferredId = null,
            IReadOnlySet<string> classFields = null)
        {
            LiveBlock b = StartLiveBlock(el, scope, sb, state, inferredId, classFields);
            RestoreLiveState(b);
            DeclareLiveFields(b);
            if (b.Target) ApplyLiveRequest(b);
            (StringBuilder body, bool skipRender) = RenderLiveContent(b);
            ScriptMap values = CollectLiveValues(b);
            StringBuilder html = BuildLiveHtml(b, values, body, skipRender);
            FinishLive(b, values, html);
        }

        /// <summary>Works out the block's ID, what proves its actions, and whether the browser's request is for it.</summary>
        private static LiveBlock StartLiveBlock(PageElement el, Scope scope, StringBuilder sb, RenderState state, string inferredId, IReadOnlySet<string> classFields)
        {
            if (state.InPlaceholder) throw new PageException("A live placeholder cannot contain another live block.");
            var ctx = state.Ctx;
            int depth = ctx.LiveParents.Count;
            if (depth > 0 && inferredId == null && !el.HasAttr("id")) throw new PageException("A nested live component needs an explicit ID.");
            string id = inferredId ?? (el.Attr("id") is string explicitId ? Interpolate(explicitId, scope, state, EscapeMode.None) : $"live-{++ctx.LiveCounter}");
            if (string.IsNullOrWhiteSpace(id) || ctx.LiveParents.Contains(id, StringComparer.Ordinal) || depth == 32)
                throw new PageException("Live components need distinct, nonempty IDs and no more than 32 parents.");
            if (ctx.LiveUnavailable?.Invoke() is string unavailable) throw new PageException(unavailable);
            string proof, actionScope;
            bool fileComponent;
            LiveProof(state, classFields, ctx, depth, id, out proof, out fileComponent, out actionScope);
            bool lazy = TemplateContract.IsRequired(el.HasAttr("lazy"), el.Attr("lazy"));
            bool defer = TemplateContract.IsRequired(el.HasAttr("defer"), el.Attr("defer"));
            if (lazy && defer) throw new PageException("A live block uses either lazy or defer.");
            var b = new LiveBlock
            {
                El = el,
                Scope = scope,
                Sb = sb,
                State = state,
                Ctx = ctx,
                InferredId = inferredId,
                ClassFields = classFields,
                Depth = depth,
                Id = id,
                Proof = proof,
                FileComponent = fileComponent,
                ActionScope = actionScope,
                LoadMode = proof == null ? null : lazy ? "visible" : defer ? "defer" : null,
                BoundFields = actionScope == null ? null : new ScriptMap(),
                Handlers = PageLive.Handlers(el),
                LiveScope = scope.Child(),
                Target = ctx.Live != null && ctx.Live.BlockId == id,
                ExpectedParents = ctx.Live != null && ctx.Live.Parents.Count >= depth &&
                    ctx.LiveParents.SequenceEqual(ctx.Live.Parents.Take(depth).Select(parent => parent.Id), StringComparer.Ordinal),
            };
            if (b.Target && (!b.ExpectedParents || depth != ctx.Live.Parents.Count)) throw new LiveExpiredException();
            return b;
        }

        private static void LiveProof(RenderState state, IReadOnlySet<string> classFields, PageContext ctx, int depth, string id, out string proof, out bool fileComponent, out string actionScope)
        {
            proof = ctx.RouteProof;
            fileComponent = proof == null && classFields?.Count > 0;
            string ownerProof = fileComponent ? "file-component\0" + ctx.SiteRoot + "\0" + ctx.EntryFile + "\0" +
                            (ctx.Request.GetValueOrDefault("path") as string ?? "/" + Path.ChangeExtension(ctx.EntryFile, null)) : proof;
            actionScope = ownerProof == null ? null : ownerProof + "\0" + state.File + "\0" + id +
                (depth == 0 ? string.Empty : "\0parents\0" + string.Join("\0", ctx.LiveParents));
        }

        /// <summary>Takes the state the browser sent back (the block's own, or its parent's when this is a child of the target), verified.</summary>
        private static void RestoreLiveState(LiveBlock b)
        {
            var ctx = b.Ctx;
            b.Restored = b.Target ? ctx.Live.State : null;
            if (!b.Target && b.ExpectedParents && ctx.Live.Parents.Count > b.Depth && ctx.Live.Parents[b.Depth].Id == b.Id)
            {
                if (b.ActionScope == null) throw new LiveExpiredException();
                var parentState = PageLive.Verify(ctx.Live.Parents[b.Depth].State, b.ActionScope + "\0state");
                if (parentState.GetValueOrDefault("pending") is true) throw new LiveExpiredException();
                b.Restored = (ScriptMap)parentState["values"];
            }

            if (b.Target && b.ActionScope != null)
            {
                var stateProof = b.FileComponent ? ctx.Live.State.GetValueOrDefault("component-proof") as string : ctx.Live.StateToken;
                var envelope = PageLive.Verify(stateProof, b.ActionScope + "\0state");
                bool pending = envelope.GetValueOrDefault("pending") is true;
                if (pending != (ctx.Live.Handler == -2) || pending && b.LoadMode == null) throw new LiveExpiredException();
                ctx.Live.State = (ScriptMap)envelope["values"];
                b.Restored = ctx.Live.State;
                b.PreviouslyBound = (ScriptMap)envelope["binds"];
                if (ctx.Live.Binds.Keys.Any(k => !b.PreviouslyBound.ContainsKey(k))) throw new LiveExpiredException();
            }
        }

        /// <summary>Declares the block's &lt;state&gt; fields, and the fields of the component class it renders.</summary>
        private static void DeclareLiveFields(LiveBlock b)
        {
            var el = b.El;
            b.Waiting = b.LoadMode != null && !b.Target && b.Restored == null;
            if (b.ClassFields?.Count > 0)
                b.ClassFields = b.ClassFields.Except(el.Children.OfType<PageElement>().Where(c => c.Name == "state")
                    .Select(c => c.Attr("name")?.TrimStart('$'))).ToHashSet(StringComparer.Ordinal);
            b.Instance = b.ClassFields?.Count > 0 && b.Scope.TryGet("this", out var self) ? self as Record : null;
            b.Initial = b.Instance?.Copy();
            (b.StateNames, b.QueryNames, b.SessionNames, b.Locked) =
                DeclareLiveState(el, b.LiveScope, b.State, b.ActionScope, b.Restored, b.Waiting, b.Instance, b.ClassFields);
        }

        /// <summary>The browser's request for this block: checks it, applies the bound values it sent, and runs the handler.</summary>
        private static void ApplyLiveRequest(LiveBlock b)
        {
            var ctx = b.Ctx;
            if (ctx.Live.Handler >= b.Handlers.Count || ctx.Live.Handler < -2 ||
                ctx.Live.Handler == -2 && b.ActionScope == null) throw new LiveExpiredException();
            if (ctx.Live.Files != null && (b.ActionScope == null || ctx.Live.Handler < 0)) throw new LiveExpiredException();
            if (b.ActionScope != null && (ctx.Live.Handler >= 0 || ctx.Live.Binds.Count > 0))
            {
                if (ctx.Live.Handler >= 0)
                {
                    var argsProof = b.FileComponent ? ctx.Live.Args.GetValueOrDefault("component-proof") as string : ctx.Live.ArgsToken;
                    ctx.Live.Args = PageLive.Verify(argsProof, HandlerScope(b.ActionScope, b.Handlers[ctx.Live.Handler]));
                }
                CheckVisibleControls(b.El, b.Id, b.State, b.LiveScope, b.StateNames, b.ActionScope, b.Locked, b.Instance, b.ClassFields);
            }
            foreach (var kv in ctx.Live.Binds)
                ApplyLiveBind(b, kv);

            if (ctx.Live.Handler >= 0) RunLiveHandler(b);
        }

        /// <summary>Sets one field a form control is bound to from the value the browser sent.</summary>
        private static void ApplyLiveBind(LiveBlock b, KeyValuePair<string, object> kv)
        {
            string[] path = kv.Key.Split('.');
            if (!b.StateNames.Contains(path[0]) || b.Locked.Contains(path[0]) ||
                !TryBinding(b.LiveScope, path, out object old, out var owner)) return;
            bool typed = b.ClassFields?.Contains(path[0]) == true;
            // A form control sends text, a number, true/false, or a list of those (a multi-select, checkboxes).
            // Untyped state takes nothing else from the browser, so a posted map can't replace a value.
            static bool Plain(object v) => v is null or string or double or bool;
            if (!typed && !Plain(kv.Value) && !(kv.Value is List<object> items && items.All(Plain)))
                throw new PageResponseSignal(new PageResult
                {
                    Status = 422, ContentType = "text/plain; charset=utf-8",
                    Body = $"The value sent for {kv.Key} isn't one a form control sends: text, a number, true or false, or a list of those.",
                });
            object next = !typed && kv.Value is string text && old is double && Values.TryNumber(text, out double number) ? number : kv.Value;
            if (BindingOf(b.El, kv.Key) is { } binding)
            {
                // @bind($age, as: int, trim): read the value before it reaches the field.
                (object converted, string problem) = BoundValues.Read(next, binding, kv.Key);
                if (problem != null) throw new PageResponseSignal(new PageResult { Status = 422, ContentType = "text/plain; charset=utf-8", Body = problem });
                next = converted;
            }
            try
            {
                if (owner == null) b.LiveScope.Assign(path[0], next);
                else
                {
                    if (typed && owner is Record nested) nested.Set(b.Ctx.Runtime.Interpreter, path[^1], next);
                    else owner[path[^1]] = next;
                    if (typed) b.LiveScope.Assign(path[0], b.Instance[path[0]]);
                }
            }
            catch (KScriptException error) when (typed)
            {
                throw new PageResponseSignal(new PageResult { Status = 422, ContentType = "text/plain; charset=utf-8", Body = error.Message });
            }
        }

        /// <summary>Runs the handler the browser asked for, with the arguments and event it sent.</summary>
        private static void RunLiveHandler(LiveBlock b)
        {
            var ctx = b.Ctx;
            var state = b.State;
            var liveScope = b.LiveScope;
            var handlerScope = liveScope.Child();
            foreach (var kv in ctx.Live.Args) handlerScope.Declare(kv.Key, kv.Value);
            ctx.Live.Event["files"] = ctx.Live.Files ?? new ScriptMap();
            handlerScope.Declare("event", ctx.Live.Event);
            // reset: puts a <state> back to its value attribute, worked out again now.
            var starts = b.El.Children.OfType<PageElement>().Where(c => c.Name == "state" && c.Attr("name") != null)
                .ToDictionary(c => c.Attr("name").TrimStart('$'), c => c.Attr("value"), StringComparer.Ordinal);
            handlerScope.Declare(HandlerShorthands.DefaultsVariable, new FieldDefault((string name, out object value) =>
            {
                value = null;
                if (!starts.TryGetValue(name, out string expr)) return false;
                value = string.IsNullOrWhiteSpace(expr) ? null : Eval(expr, liveScope, state);
                return true;
            }));
            KScriptHost host = ctx.Runtime.Interpreter.Host;
            bool previousCanWrite = host.CanWriteFiles;
            ctx.InLiveAction = true;
            host.CanWriteFiles = ctx.CanWriteLiveFiles;
            try { ctx.Runtime.RunHandler(b.Handlers[ctx.Live.Handler].Value ?? string.Empty, handlerScope, state.Module); }
            finally
            {
                host.CanWriteFiles = previousCanWrite;
                ctx.InLiveAction = false;
            }
            // A list or nested map can be changed in place inside an action without assigning its field.
            if (b.Instance != null)
                foreach (string name in b.ClassFields)
                    if (b.Instance[name] is List<object> or ScriptMap && !SameClassValue(b.Initial[name], b.Instance[name]))
                        liveScope.Assign(name, b.Instance[name]);
        }

        /// <summary>Renders what is inside the block, unless the browser asked to keep what it has.</summary>
        private static (StringBuilder Body, bool SkipRender) RenderLiveContent(LiveBlock b)
        {
            var state = b.State;
            // render() ran before the state came back from the browser and before the action, so anything it worked
            // out from a field (.surface, $marks) is from the first state. Run it again with the fields as they are now.
            if (b.Instance != null && state.RenderScope != null && b.ClassFields.Any(name => !SameClassValue(b.Initial[name], b.Instance[name])))
                RenderAgain(b.Instance, state);

            var body = new StringBuilder();
            var inner = state.With(liveScope: b.LiveScope);
            inner.ActionScope = b.ActionScope;
            inner.Handlers = b.Handlers;
            inner.BoundFields = b.BoundFields;
            inner.VisibleActions = null;
            inner.UploadFields = null;
            inner.StreamTargets = null;
            inner.LockedFields = b.Locked;
            bool skipRender = b.Target && b.Ctx.SkipLiveRender;
            if (skipRender) b.BoundFields = b.PreviouslyBound;
            else RenderLiveChildren(b.El, b.Id, b.LiveScope, body, inner, b.Waiting);
            return (body, skipRender);
        }

        /// <summary>The values of the block's state fields, as they travel to the browser.</summary>
        private static ScriptMap CollectLiveValues(LiveBlock b)
        {
            var values = new ScriptMap();
            foreach (var name in b.StateNames)
            {
                b.LiveScope.TryGet(name, out var v);
                // The route supplies fresh props on every request. Only persist class fields changed by an action.
                if (b.Instance != null && b.ClassFields.Contains(name) && b.Restored?.ContainsKey(name) != true &&
                    SameClassValue(b.Initial[name], v)) continue;
                if (v is ICallable) throw new PageException($"State ${name} holds a lambda, which can't be sent to the browser.");
                values[name] = v;
            }
            return values;
        }

        /// <summary>The block's tag, with its state, its other data-ks-* attributes and its own attributes, around the rendered body.</summary>
        private static StringBuilder BuildLiveHtml(LiveBlock b, ScriptMap values, StringBuilder body, bool skipRender)
        {
            var el = b.El;
            var ctx = b.Ctx;
            string tag = el.Attr("as") ?? "div";
            var html = new StringBuilder();
            html.Append('<').Append(tag).Append(" data-ks-live=\"").Append(Values.HtmlEscape(b.Id)).Append('"');
            string stateToken = b.ActionScope == null ? PageLive.Sign(values) : PageLive.Sign(
                new ScriptMap { ["values"] = values, ["binds"] = b.BoundFields, ["pending"] = b.Waiting }, b.ActionScope + "\0state");
            if (b.FileComponent) stateToken = FileLiveToken(stateToken);
            if (b.Proof != null) html.Append(" data-ks-route=\"").Append(Values.HtmlEscape(b.Proof)).Append('"');
            html.Append(" data-ks-state=\"").Append(Values.HtmlEscape(stateToken)).Append('"');
            if (b.Waiting) html.Append(" data-ks-live-lazy=\"").Append(b.LoadMode).Append('"');
            if (skipRender) html.Append(" data-ks-live-preserve");
            if (b.Target && ctx.LiveEffects.Count > 0)
                html.Append(" data-ks-events=\"").Append(Values.HtmlEscape(Values.ToJson(ctx.LiveEffects))).Append('"');
            if (b.Target && ctx.LiveRedirect != null)
                html.Append(" data-ks-redirect=\"").Append(Values.HtmlEscape(ctx.LiveRedirect)).Append('"');
            if (b.Target && ctx.LiveDownload != null)
                html.Append(" data-ks-download=\"").Append(Values.HtmlEscape(Values.ToJson(ctx.LiveDownload))).Append('"');
            AppendQueryAttribute(b, values, html);
            foreach (var a in el.Attributes.Where(a => a.Name is not ("id" or "as" or "lazy" or "defer")))
            {
                if (a.Value == null) html.Append(' ').Append(a.SourceName ?? a.Name);
                else html.Append(' ').Append(a.SourceName ?? a.Name).Append("=\"").Append(Interpolate(a.Value, b.Scope, b.State, EscapeMode.Html).Replace("\"", "&quot;")).Append('"');
            }
            html.Append(" id=\"").Append(Values.HtmlEscape(b.Id)).Append("\">");
            if (b.InferredId != null && b.State.Markdown) html.Append(PageMarkdown.ToHtml(body.ToString()));
            else html.Append(body);
            html.Append("</").Append(tag).Append('>');
            return html;
        }

        /// <summary>data-ks-query: the state fields kept in the URL.</summary>
        private static void AppendQueryAttribute(LiveBlock b, ScriptMap values, StringBuilder html)
        {
            if (b.QueryNames.Count == 0) return;
            var parameters = new ScriptMap(StringComparer.Ordinal);
            foreach (var entry in b.QueryNames)
            {
                object value = values[entry.Key];
                if (value is not (null or string or double or bool))
                    throw new PageException($"State ${entry.Key} must be text, a number, a boolean or null to sync with the URL.");
                parameters.Add(entry.Value, value);
            }
            html.Append(" data-ks-query=\"").Append(Values.HtmlEscape(Values.ToJson(parameters))).Append('"');
        }

        /// <summary>For the block the browser asked for, answers with just its HTML; otherwise adds it to the page.</summary>
        private static void FinishLive(LiveBlock b, ScriptMap values, StringBuilder html)
        {
            if (b.Target)
            {
                foreach (var entry in b.SessionNames)
                    b.Ctx.Runtime.SetSessionState(entry.Value, values[entry.Key]);
                MemoryGuard.Before((long)html.Length * sizeof(char));
                b.Ctx.Live.Output = html.ToString();
                var result = new PageResult { Body = b.Ctx.Live.Output };
                if (b.Proof != null) result.Headers["X-KScript-Fragment"] = "1";
                throw new PageResponseSignal(result);
            }
            MemoryGuard.Before(((long)b.Sb.Length + html.Length) * sizeof(char));
            b.Sb.Append(html);
        }

        /// <summary>Runs a script component's render() again and gives the template the new run's locals.</summary>
        private static void RenderAgain(Record instance, RenderState state)
        {
            var call = state.Module.Globals.Child();
            call.Declare("component", instance);
            var again = state.Ctx.Runtime.Evaluate("$component->render()", call, state.Module) as ComponentTemplate
                ?? throw new PageException($"{instance.Type.Name}->render() must return a Component.");
            state.RenderScope.TakeVariables(again.Scope);
        }

        private static (List<string> Names, Dictionary<string, string> Queries, Dictionary<string, string> Sessions, HashSet<string> Locked)
            DeclareLiveState(PageElement el, Scope liveScope, RenderState state, string actionScope,
                ScriptMap restored, bool waiting, Record instance, IReadOnlySet<string> classFields)
        {
            var ctx = state.Ctx;
            var stateNames = new List<string>();
            var queryNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var sessionNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var locked = new HashSet<string>(StringComparer.Ordinal);
            if (waiting) return (stateNames, queryNames, sessionNames, locked);
            RestoreClassFields(liveScope, restored, instance, classFields, ctx, stateNames);
            foreach (var st in el.Children.OfType<PageElement>().Where(c => c.Name == "state"))
            {
                string name = (st.Attr("name") ?? throw new PageException("<state> needs a name, e.g. <state name=\"count\" value=\"0\" />.")).TrimStart('$');
                stateNames.Add(name);
                if (TemplateContract.IsRequired(st.HasAttr("locked"), st.Attr("locked"))) locked.Add(name);
                string session = st.Attr("session");
                ReadSessionKey(ctx, sessionNames, st, name, session);
                string query = st.Attr("query");
                if (query != null && (query.Length == 0 || query.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_') ||
                    queryNames.ContainsValue(query) || !queryNames.TryAdd(name, query)))
                    throw new PageException("Each live state query parameter needs a unique name using letters, digits, hyphens or underscores.");
                if (restored?.TryGetValue(name, out var sent) == true)
                {
                    liveScope.Declare(name, sent);
                    continue;
                }
                string expr = st.Attr("value") ?? (st.Children.OfType<PageText>().Any() ? string.Concat(st.Children.OfType<PageText>().Select(t => t.Text)) : null);
                object initial = expr == null || expr.Trim().Length == 0 ? null : Eval(expr, liveScope, state);
                if (session != null && ctx.Runtime.TryGetSessionState(session, out object stored)) initial = stored;
                initial = ReadQueryValue(ctx, query, initial);
                liveScope.Declare(name, initial);
            }
            return (stateNames, queryNames, sessionNames, locked);
        }

        private static void RestoreClassFields(Scope liveScope, ScriptMap restored, Record instance, IReadOnlySet<string> classFields, PageContext ctx, List<string> stateNames)
        {
            if (instance != null)
            {
                foreach (string name in classFields)
                {
                    stateNames.Add(name);
                    liveScope.BindField(instance, name, ctx.Runtime.Interpreter);
                    if (restored?.TryGetValue(name, out object previous) != true) continue;
                    try { liveScope.Assign(name, previous); }
                    catch (KScriptException) { throw new LiveExpiredException(); }
                }
            }
        }

        private static void ReadSessionKey(PageContext ctx, Dictionary<string, string> sessionNames, PageElement st, string name, string session)
        {
            if (st.HasAttr("session"))
            {
                if (string.IsNullOrWhiteSpace(session) || session.Length > 120 || sessionNames.ContainsValue(session) ||
                    !sessionNames.TryAdd(name, session))
                    throw new PageException("Session-backed live state needs a unique key of 1–120 characters.");
                if (ctx.RouteProof == null)
                    throw new PageException("Session-backed live state needs a page served by KScript HTTP.");
            }
        }

        private static object ReadQueryValue(PageContext ctx, string query, object initial)
        {
            if (query != null && ctx.Request.GetValueOrDefault("query") is ScriptMap parameters &&
                                parameters.TryGetValue(query, out object parameter))
            {
                string text = Values.ToStr(parameter);
                initial = initial switch
                {
                    double when Values.TryNumber(text, out double number) && double.IsFinite(number) => number,
                    bool when bool.TryParse(text, out bool boolean) => boolean,
                    null or string => text,
                    _ => initial,
                };
            }

            return initial;
        }

        // An old screen may contain controls or loop rows the current user can no longer see. Render its
        // bindings against today's server data before accepting input. Each loop action signs its current
        // locals. The isolated copy keeps template assignments during this check out of the next render.
        private static void RenderLiveChildren(PageElement el, string id, Scope scope, StringBuilder output, RenderState state, bool waiting = false)
        {
            var parents = state.Ctx.LiveParents;
            var occurrences = state.Ctx.LiveComponentOccurrences;
            state.Ctx.LiveComponentOccurrences = null;
            parents.Add(id);
            try
            {
                var placeholder = el.Children.OfType<PageElement>().FirstOrDefault(child => child.Name == "placeholder");
                if (waiting)
                {
                    if (placeholder == null) return;
                    var preview = state.With();
                    preview.InPlaceholder = true;
                    RenderNodes(placeholder.Children, scope.Child(), output, preview);
                }
                else
                {
                    var children = placeholder == null ? el.Children :
                        el.Children.Where(child => child is not PageElement { Name: "placeholder" }).ToList();
                    RenderNodes(children, scope, output, state);
                }
            }
            finally
            {
                parents.RemoveAt(parents.Count - 1);
                state.Ctx.LiveComponentOccurrences = occurrences;
            }
        }

        private static void CheckVisibleControls(PageElement el, string id, RenderState state, Scope liveScope, List<string> stateNames, string actionScope,
            HashSet<string> lockedFields, Record instance, IReadOnlySet<string> classFields)
        {
            var probeScope = liveScope.Child();
            var values = new ScriptMap();
            foreach (string name in stateNames)
            {
                if (instance != null && classFields.Contains(name)) continue;
                liveScope.TryGet(name, out object value);
                values[name] = value;
            }
            foreach (var kv in (ScriptMap)Values.ParseJson(Values.ToJson(values))) probeScope.Declare(kv.Key, kv.Value);
            if (instance != null)
            {
                var copy = instance.Copy();
                probeScope.Declare("this", copy);
                foreach (string name in classFields) probeScope.BindField(copy, name, state.Ctx.Runtime.Interpreter);
            }
            var probe = state.With(liveScope: probeScope);
            probe.ActionScope = actionScope;
            probe.Handlers = PageLive.Handlers(el);
            probe.BoundFields = new ScriptMap();
            probe.VisibleActions = new HashSet<string>(StringComparer.Ordinal);
            probe.UploadFields = new HashSet<string>(StringComparer.Ordinal);
            probe.StreamTargets = new HashSet<string>(StringComparer.Ordinal);
            probe.LockedFields = lockedFields;
            RenderLiveChildren(el, id, probeScope, new StringBuilder(), probe);
            var ev = state.Ctx.Live;
            if ((ev.Handler >= 0 && !probe.VisibleActions.Contains(ev.ArgsToken)) || ev.Binds.Keys.Any(k => !probe.BoundFields.ContainsKey(k)) ||
                ev.Files?.Keys.Any(k => !probe.UploadFields.Contains(k)) == true)
                throw new LiveExpiredException();
            state.Ctx.LiveStreamTargets = probe.StreamTargets;
        }

        private static string HandlerScope(string blockScope, PageAttribute handler) =>
            blockScope + "\0action:" + handler.HandlerIndex + "\0" + handler.Name + "\0" + handler.Value;

        // The file server authenticates its request before resolving the page. Carry the class-component proof
        // inside that existing signed envelope, then verify it against the resolved component and visible controls.
        private static string FileLiveToken(string proof) =>
            PageLive.Sign(new ScriptMap { ["component-proof"] = proof });

        // Server props can contain cycles, callbacks or opaque secrets. Compare in memory so an unchanged
        // value never needs to be serialised or compared through user-facing operators.
        private static bool SameClassValue(object previous, object current, HashSet<(object, object)> visited = null)
        {
            if (ReferenceEquals(previous, current)) return true;
            if (previous is ScriptMap map && current is ScriptMap otherMap)
            {
                if (map.Count != otherMap.Count) return false;
                visited ??= new();
                return !visited.Add((previous, current)) || map.All(pair => otherMap.TryGetValue(pair.Key, out var value) &&
                    SameClassValue(pair.Value, value, visited));
            }
            if (previous is List<object> list && current is List<object> otherList)
            {
                if (list.Count != otherList.Count) return false;
                visited ??= new();
                return !visited.Add((previous, current)) || list.Zip(otherList).All(pair => SameClassValue(pair.First, pair.Second, visited));
            }
            return Equals(previous, current);
        }

        /// <summary>Variables declared between a handler's element and its live block, e.g. the loop item.</summary>
        private static ScriptMap LocalVariables(Scope scope, Scope liveScope)
        {
            var locals = new ScriptMap();
            for (var s = scope; s != null && s != liveScope; s = s.Parent)
            {
                foreach (var kv in s.OwnVariables)
                {
                    if (kv.Value is ICallable || locals.ContainsKey(kv.Key)) continue;
                    locals[kv.Key] = kv.Value;
                }
            }
            return locals;
        }
    }
}
