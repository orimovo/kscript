using System.Runtime.CompilerServices;
using KScript.Syntax;
using KScript.Syntax.Text;

namespace KScript.Runtime
{
    /// <summary>
    /// Variables. Each element body, loop iteration and function call gets a child scope, so a &lt;let&gt; lives until
    /// the end of its parent element and nothing leaks out of loops or functions.
    /// </summary>
    public sealed class Scope
    {
        private readonly ScopeVariables vars = new ScopeVariables();

        /// <summary>How many names this scope holds itself, variables and functions: what a page runtime used again checks is unchanged.</summary>
        internal int OwnCount => vars.Count + (functions?.Count ?? 0);
        // The functions @name calls: fn declarations, a type's methods and imported functions. They are kept apart
        // from the $name variables, so $run = 5 never replaces fn run() and fn run() never replaces $run. Made the
        // first time the scope gets one; written under vars' lock, read without a lock like vars.
        private ScopeVariables functions;
        private HashSet<string> constants;
        // $count: int = 1 keeps its type: what a later $count = ... is converted to.
        private Dictionary<string, string> types;
        private PatternLiteralScope inheritedPatterns;
        private PatternLiteralScope visiblePatterns;

        // A component method and its live template can share a typed record field as a lexical variable.
        private sealed record FieldBinding(Record Record, string Name, Interpreter Interpreter)
        {
            internal object Value => Record.Get(Name);
            internal void Set(object value) => Record.Set(Interpreter, Name, value);
        }

        internal void BindField(Record record, string field, Interpreter interpreter) =>
            Declare(field, new FieldBinding(record, field, interpreter));

        public Scope(Scope parent = null) { Parent = parent; }

        public Scope Parent { get; }

        // A normalize rule can call methods of the value being normalized with @name.
        internal (RefinedType Type, object Input)? Normalizing { get; init; }

        public Scope Child() => new Scope(this);

        internal void DeclareFreshSingle(string[] names, object value) => vars.FillSingle(names, value);

        public Scope Root
        {
            get
            {
                Scope s = this;
                while (s.Parent != null) s = s.Parent;
                return s;
            }
        }

        /// <summary>The variable <c>$name</c> (or a type, or a const), never a function: <c>@name</c> is found with <see cref="TryGetFunction"/>.</summary>
        public bool TryGet(string name, out object value)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                // Reading takes no lock (see ScopeVariables).
                if (s.vars.TryGetValue(name, out value))
                {
                    if (value is FieldBinding field) value = field.Value;
                    return true;
                }
            }
            value = null;
            return false;
        }

        /// <summary>
        /// The list a variable keeps to itself (see ScopeVariables.OwnedList), without handing it out: for a read that
        /// doesn't keep it. False for anything else, which the caller reads as usual.
        /// </summary>
        internal bool TryPeekList(string name, out List<object> list)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (!s.vars.TryGetStored(name, out object stored)) continue;
                if (stored is ScopeVariables.OwnedList owned)
                {
                    list = owned.List;
                    return true;
                }
                break;
            }
            list = null;
            return false;
        }

        internal NumericList PeekNumbers(string name) => (PeekStored(name) as ScopeVariables.OwnedList)?.Numbers;

        internal object PeekStored(string name)
        {
            for (Scope s = this; s != null; s = s.Parent)
                if (s.vars.TryGetStored(name, out object stored)) return stored;
            return null;
        }

        // Checking an unquoted argument's name must not hand out an unrelated list or string.
        internal bool NamesType(string name)
        {
            object stored = PeekStored(name);
            return (stored is FieldBinding field ? field.Value : stored) is IDeclaredType;
        }

        public bool Has(string name)
        {
            // Without reading the value, so a list the variable keeps to itself stays its own (see ScopeVariables.OwnedList).
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (s.vars.ContainsKey(name)) return true;
            }
            return false;
        }

        /// <summary>
        /// The function <c>@name</c> calls from here: a method of the value a normalize rule is checking, else the
        /// innermost function declared with that name. Variables are never looked at: <c>$name</c> is a different thing.
        /// </summary>
        internal bool TryGetFunction(string name, out object value, bool includeMethods = true)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (includeMethods && s.Normalizing is { } normalizer
                    && normalizer.Type.TryFindMethod(name, out RefinedType owner, out var method))
                {
                    value = owner.Module.Interpreter.BindRefinedMethod(normalizer.Input, owner, method, normalizer.Type);
                    return true;
                }
                if (Volatile.Read(ref s.functions) is { } own && own.TryGetStored(name, out value)) return true;
            }
            value = null;
            return false;
        }

        /// <summary>True if a function of this name is visible from here (see <see cref="TryGetFunction"/>).</summary>
        public bool HasFunction(string name)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (Volatile.Read(ref s.functions) is { } own && own.ContainsKey(name)) return true;
            }
            return false;
        }

        /// <summary>True if this scope itself declares a function of this name.</summary>
        public bool HasOwnFunction(string name) => Volatile.Read(ref functions) is { } own && own.ContainsKey(name);

        /// <summary>True if a variable or a function of this name is visible from here.</summary>
        public bool HasAny(string name) => Has(name) || HasFunction(name);

        /// <summary>
        /// The function <c>@name</c> if there is one, else the variable <c>$name</c>: for a name written without either
        /// sign, such as <c>fn="report"</c>, which the caller then checks is a function.
        /// </summary>
        public bool TryGetAny(string name, out object value) => TryGetFunction(name, out value, includeMethods: false) || TryGet(name, out value);

        /// <summary>
        /// What an attribute or setting naming a function by its name (<c>fn="report"</c>, a route's controller) means:
        /// the function of that name, else a variable holding one (<c>$handler = fn(x) =&gt; ...</c>).
        /// </summary>
        public bool TryGetCallable(string name, out object value)
        {
            if (TryGetFunction(name, out value, includeMethods: false)) return true;
            if (TryGet(name, out value) && Values.Unwrap(value) is ICallable) return true;
            value = null;
            return false;
        }

        /// <summary>The names <see cref="TryGetCallable"/> finds from here, for a "did you mean".</summary>
        public IEnumerable<string> CallableNames() =>
            FunctionNames().Concat(Names().Where(n => TryGet(n, out object f) && Values.Unwrap(f) is ICallable)).Distinct(StringComparer.Ordinal);

        /// <summary>Declares (or redeclares) a function in this scope: what <c>@name</c> calls.</summary>
        public void DeclareFunction(string name, object fn)
        {
            lock (vars)
            {
                ScopeVariables own = functions;
                if (own == null)
                {
                    own = new ScopeVariables();
                    own[name] = fn;
                    Volatile.Write(ref functions, own);
                    return;
                }
                own[name] = fn;
            }
        }

        /// <summary>The functions declared in this scope itself.</summary>
        public IReadOnlyList<KeyValuePair<string, object>> OwnFunctions
        {
            get
            {
                if (Volatile.Read(ref functions) is not { } own) return Array.Empty<KeyValuePair<string, object>>();
                lock (vars) return own.ToList();
            }
        }

        /// <summary>Every visible function name, innermost first.</summary>
        public IEnumerable<string> FunctionNames()
        {
            var seen = new HashSet<string>();
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (Volatile.Read(ref s.functions) is not { } own) continue;
                List<string> keys;
                lock (s.vars) keys = own.Keys.ToList();
                foreach (string k in keys)
                {
                    if (seen.Add(k)) yield return k;
                }
            }
        }

        /// <summary>Where <see cref="SeeFunction"/> found a script function: how many scopes up, in which set, as it was then.</summary>
        internal sealed record FunctionSeen(int Depth, ScopeVariables Vars, long Version, UserFunction Function);

        /// <summary>
        /// The script function <c>TryGetFunction(name, out value)</c> finds from here, when that is still the one
        /// <paramref name="seen"/> found: no scope on the way has a function of the name or a normalizer, and the one it
        /// was found in hasn't set the name since. Null when that can't be told this way.
        /// </summary>
        internal UserFunction SeenFunction(string name, FunctionSeen seen)
        {
            Scope s = this;
            for (int i = 0; i < seen.Depth; i++)
            {
                if (s.Normalizing.HasValue || Volatile.Read(ref s.functions) is { } own && own.ContainsKey(name)) return null;
                s = s.Parent;
                if (s == null) return null;
            }
            // A set belongs to one scope, whose normalizer never changes; it had none when it was seen.
            return ReferenceEquals(Volatile.Read(ref s.functions), seen.Vars) && seen.Vars.Version == seen.Version ? seen.Function : null;
        }

        /// <summary>
        /// Where <c>TryGetFunction(name, out value)</c> finds the name, when it finds a script function with no
        /// normalizer on the way; else null.
        /// </summary>
        internal FunctionSeen SeeFunction(string name)
        {
            int depth = 0;
            for (Scope s = this; s != null; s = s.Parent, depth++)
            {
                if (s.Normalizing.HasValue) return null;
                if (Volatile.Read(ref s.functions) is not { } own) continue;
                // Read before the value, so a change made in between is one SeenFunction notices.
                long version = own.Version;
                if (own.TryGetStored(name, out object value)) return value is UserFunction fn ? new FunctionSeen(depth, own, version, fn) : null;
            }
            return null;
        }

        /// <summary>True if the variable is declared in this scope itself (not a parent).</summary>
        public bool HasOwn(string name)
        {
            return vars.ContainsKey(name);
        }

        /// <summary>
        /// The variable, when this scope itself holds it as a plain value (not a record's field): what
        /// <see cref="TryGet(string, out object)"/> would give. <paramref name="hint"/> is where to look first (see
        /// <see cref="ScopeVariables.TryGetValueAt"/>).
        /// </summary>
        internal bool TryGetOwnPlain(string name, ref int hint, out object value) =>
            vars.TryGetValueAt(name, ref hint, out value) && value is not FieldBinding;

        /// <summary>True if this scope itself holds the variable as a plain value, not as a record's field.</summary>
        internal bool HasOwnPlain(string name) => vars.TryGetStored(name, out object value) && value is not FieldBinding;

        /// <summary>Declares (or redeclares) a variable in this scope.</summary>
        public void Declare(string name, object value, bool isConst = false) => Declare(name, value, isConst, type: null);

        /// <summary>Declares a variable with the type it keeps (<c>$count: int = 1</c>): later assignments are converted to it.</summary>
        public void Declare(string name, object value, bool isConst, string type)
        {
            lock (vars)
            {
                if (constants != null && constants.Contains(name))
                    throw new KScriptException($"${name} is const and can't be declared again.", ErrorTypes.Const);
                // The const first: IsConst reads the names without the lock.
                if (isConst) (constants ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
                // The type too: DeclaredType reads the names without the lock when the scope has no types.
                if (type != null) (types ??= new Dictionary<string, string>(StringComparer.Ordinal))[name] = type;
                else types?.Remove(name);
                SetValue(name, value);
            }
        }

        /// <summary>
        /// Declares distinct names at once, as <see cref="Declare(string, object, bool)"/> would one by one, in a scope
        /// just made that no other code has seen yet (so no lock is taken). <paramref name="names"/> is kept and must
        /// not change; <paramref name="values"/> becomes the scope's.
        /// </summary>
        internal void DeclareFresh(string[] names, object[] values)
        {
            if (constants == null && types == null && visiblePatterns == null && vars.TryFill(names, values)) return;
            for (int i = 0; i < names.Length; i++) Declare(names[i], values[i]);
        }

        /// <summary>
        /// Swaps this scope's own variables for <paramref name="source"/>'s, consts included. A live component
        /// runs render() again after an action and its page keeps reading the first run's scope, so the new
        /// locals go there.
        /// </summary>
        internal void TakeVariables(Scope source)
        {
            if (ReferenceEquals(source, this)) return;
            lock (vars)
            lock (source.vars)
            {
                vars.Clear();
                // The consts before the names, which IsConst reads without the lock.
                constants = source.constants == null ? null : new HashSet<string>(source.constants, StringComparer.Ordinal);
                foreach (var entry in source.vars) vars[entry.Key] = entry.Value;
                if (Volatile.Read(ref source.functions) is { } theirs)
                {
                    var own = new ScopeVariables();
                    foreach (var entry in theirs) own[entry.Key] = entry.Value;
                    Volatile.Write(ref functions, own);
                }
                else Volatile.Write(ref functions, null);
                types = source.types == null ? null : new Dictionary<string, string>(source.types, StringComparer.Ordinal);
                visiblePatterns = null;
            }
        }

        /// <summary>The type a variable was declared with (<c>$count: int = 1</c> gives int), or null when it has none.</summary>
        public string DeclaredType(string name)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (!s.vars.ContainsKey(name)) continue;
                if (Volatile.Read(ref s.types) == null) return null;
                lock (s.vars)
                {
                    if (s.vars.ContainsKey(name)) return s.types != null && s.types.TryGetValue(name, out string type) ? type : null;
                }
            }
            return null;
        }

        /// <summary>
        /// For <c>$name[i] = v</c> and <c>$name.key = v</c>: the list, map, record or graph the variable holds, as the
        /// variable may change it (see <see cref="Ownership"/>). One it doesn't own yet (another variable holds it, a
        /// method made it) is copied, and the copy put in the variable. A record's field read as a variable inside the
        /// record's method is the record's to own. False when there is no such variable.
        /// </summary>
        internal bool WritableVariable(string name, out object value)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (!s.vars.ContainsKey(name)) continue;
                lock (s.vars)
                {
                    if (!s.vars.TryGetStored(name, out object stored)) continue;
                    if (stored is FieldBinding field)
                    {
                        value = Ownership.WritableItem(field.Record, field.Name) ?? field.Value;
                        return true;
                    }
                    value = ScopeVariables.Read(stored);
                    object unwrapped = Values.Unwrap(value);
                    // .next() inside a method runs on the record the method runs on ($this), which it changes in place.
                    if (name == ExpressionParser.ItemParameter && TryGet("this", out object self) && ReferenceEquals(Values.Unwrap(self), unwrapped))
                        return true;
                    if (Ownership.Copies(unwrapped) && !Ownership.Owns(Ownership.Variable, unwrapped) && ReferenceEquals(unwrapped, value))
                    {
                        value = Ownership.Writable(Ownership.Variable, unwrapped);
                        s.SetValue(name, value);
                    }
                    return true;
                }
            }
            value = null;
            return false;
        }

        /// <summary>Updates an existing variable wherever it was declared.</summary>
        public void Assign(string name, object value)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                lock (s.vars)
                {
                    if (!s.vars.TryGetStored(name, out object old)) continue;
                    if (s.constants != null && s.constants.Contains(name))
                        throw new KScriptException($"${name} is const, so it can't be changed.", ErrorTypes.Const);
                    if (old is FieldBinding field) field.Set(value);
                    else s.SetValue(name, value);
                    return;
                }
            }
            string close = Spelling.Closest(name, Names());
            throw new KScriptException(Wording.Of($"${name} is not defined, so it can't be set. Declare it first with <let name=\"{name}\" value=\"...\" />.")
                + (close != null ? $" Did you mean ${close}?" : string.Empty), ErrorTypes.Name);
        }

        /// <summary>
        /// Changes a variable that has no declared type, isn't const and isn't a record field, in one walk. False (and
        /// nothing changed) for any other: the caller takes the full path, which says what is wrong.
        /// </summary>
        internal bool TryAssignPlain(string name, object value) => AssignPlain(name, value) == PlainAssign.Assigned;

        /// <summary>What <see cref="AssignPlain"/> did.</summary>
        internal enum PlainAssign
        {
            /// <summary>No scope holds the variable (see <see cref="Has"/>).</summary>
            Missing,
            Assigned,
            /// <summary>The variable is typed, const or a record field: the full path sets it, or says what is wrong.</summary>
            Refused,
        }

        /// <summary>
        /// <see cref="TryAssignPlain"/> that also says when no scope holds the variable, so a caller that would
        /// declare it then needn't walk the scopes twice.
        /// </summary>
        internal PlainAssign AssignPlain(string name, object value)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (!s.vars.ContainsKey(name)) continue;
                lock (s.vars)
                {
                    // Read and set with the one look (see ScopeVariables.Place).
                    ref object place = ref s.vars.Place(name);
                    if (Unsafe.IsNullRef(ref place) || place is FieldBinding) return PlainAssign.Refused;
                    if (s.constants != null && s.constants.Contains(name)) return PlainAssign.Refused;
                    if (s.types != null && s.types.ContainsKey(name)) return PlainAssign.Refused;
                    // With no pattern types to look after and no function to move the version on from, SetValue only sets it.
                    if (s.visiblePatterns == null && place is not UserFunction) place = value;
                    else s.SetValue(name, value);
                    return PlainAssign.Assigned;
                }
            }
            return PlainAssign.Missing;
        }

        /// <summary>
        /// <c>$x op= number</c> for a variable that holds a number and has no const, type or record field to keep: read,
        /// worked out and set with one look under the lock. False (and nothing changed) for anything else, which the
        /// caller then does the long way.
        /// </summary>
        internal bool TryUpdateNumber(string name, string binary, double by)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (!s.vars.ContainsKey(name)) continue;
                lock (s.vars)
                {
                    if (s.constants != null && s.constants.Contains(name) || s.types != null && s.types.ContainsKey(name) || s.visiblePatterns != null) return false;
                    ref object place = ref s.vars.Place(name);
                    if (Unsafe.IsNullRef(ref place)) return false;
                    // The number the variable keeps to itself changes in place; the first += makes it one.
                    if (place is ScopeVariables.OwnedNumber owned)
                    {
                        if (!Interpreter.PlainNumber(binary, owned.Value, by, out double next)) return false;
                        owned.Value = next;
                        return true;
                    }
                    if (place is not double x || !Interpreter.PlainNumber(binary, x, by, out double result)) return false;
                    place = new ScopeVariables.OwnedNumber(result);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// A variable a loop may keep in a slot while it runs (see FastBlocks.Borrowing): the scope that holds it, and its
        /// value as stored, owned list or text included, and whether it is const and the type it was declared with, which
        /// can't change while the loop runs. Null for a name not set, a function, a type or a record field,
        /// and, when the loop sets it, a const or a typed variable, which the long way checks.
        /// </summary>
        internal Scope TryBorrow(string name, bool assigned, bool appends, out object stored, out bool constant, out string type)
        {
            stored = null;
            constant = false;
            type = null;
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (!s.vars.ContainsKey(name)) continue;
                lock (s.vars)
                {
                    if (!s.vars.TryGetStored(name, out object held) || held is FieldBinding or UserFunction or IDeclaredType) return null;
                    // A slot holds a number as itself.
                    if (held is ScopeVariables.OwnedNumber number) held = Boxes.Of(number.Value);
                    // A list declared with a type of item that the loop only adds to with += [...] is borrowed: the
                    // loop checks each item, and gives the list back to be converted as ever when one isn't of the type.
                    if (assigned && (s.constants != null && s.constants.Contains(name) || s.visiblePatterns != null
                        || s.types != null && s.types.TryGetValue(name, out string typed) && !(appends && AppendsItems(typed))))
                        return null;
                    stored = held;
                    constant = s.constants != null && s.constants.Contains(name);
                    type = s.types != null && s.types.TryGetValue(name, out string declared) ? declared : null;
                    return s;
                }
            }
            return null;
        }

        /// <summary>Puts back the value of a variable <see cref="TryBorrow"/> lent, as stored.</summary>
        internal void GiveBack(string name, object stored)
        {
            lock (vars) SetValue(name, stored);
        }

        /// <summary>
        /// As <see cref="TryAssignPlain"/>, and also for a variable declared with a plain type that the value already is
        /// (<c>$used: set</c> given a set, <c>$count: int</c> a whole number), which converting would give back as it is:
        /// <c>$used += $digit</c> in a loop then costs what it does on an untyped variable.
        /// </summary>
        internal bool TryAssignKept(string name, object value)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (!s.vars.ContainsKey(name)) continue;
                lock (s.vars)
                {
                    if (!s.vars.TryGetStored(name, out object old) || old is FieldBinding) return false;
                    if (s.constants != null && s.constants.Contains(name)) return false;
                    if (s.types != null && s.types.TryGetValue(name, out string type) && !AlreadyOf(type, value)) return false;
                    s.SetValue(name, value);
                    return true;
                }
            }
            return false;
        }

        private static bool AlreadyOf(string type, object value) => type switch
        {
            "any" => true,
            "set" => value is SetValue,
            "list" => value is List<object>,
            "map" => value != null && value.GetType() == typeof(ScriptMap),
            "string" => value is string,
            "bool" => value is bool,
            "number" or "float" => value is double,
            "int" => value is double whole && Math.Truncate(whole) == whole && !double.IsInfinity(whole),
            _ => false,
        };

        /// <summary>Whether <see cref="TryAssignPlain"/> would set the variable, without setting it.</summary>
        internal bool CanAssignPlain(string name)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (!s.vars.ContainsKey(name)) continue;
                lock (s.vars)
                {
                    if (!s.vars.TryGetStored(name, out object old) || old is FieldBinding) return false;
                    return (s.constants == null || !s.constants.Contains(name)) && (s.types == null || !s.types.ContainsKey(name));
                }
            }
            return false;
        }

        /// <summary>
        /// <c>$list += [items]</c>, <c>$list += item</c> or <c>$text += 'more'</c>, done in place when the variable alone
        /// holds its list or text: a loop that builds one up then takes time in step with its length, not its square.
        /// The variable ends up exactly as <c>$x = $x + ...</c> would leave it: the first <c>+=</c> copies the value, as
        /// <c>+</c> does, into a list or text the variable keeps to itself (see <see cref="ScopeVariables.OwnedList"/>),
        /// and later ones add to that until the variable is read. False (and nothing changed) for anything else: a
        /// const, a record field, a value of another kind, a declared type other than a list of a basic type or
        /// string, or a result past the limits <c>+</c> has. The caller then takes the full path, which also gives
        /// the errors.
        /// </summary>
        internal bool TryAppend(string name, object value, Interpreter interpreter, Module module)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                // Most += add numbers: those are told apart without the lock.
                if (!s.vars.TryGetStored(name, out object seen)) continue;
                if (seen is not (ScopeVariables.OwnedList or List<object> or ScopeVariables.OwnedText or string)) return false;
                lock (s.vars)
                {
                    if (!s.vars.TryGetStored(name, out object stored) || stored is FieldBinding) return false;
                    if (s.constants != null && s.constants.Contains(name)) return false;
                    string type = s.types != null && s.types.TryGetValue(name, out string declared) ? declared : null;
                    object appended = null;
                    switch (stored)
                    {
                        case ScopeVariables.OwnedList or List<object>:
                        {
                            List<object> items = ScopeVariables.ItemsOf(value);
                            if (items == null) return false;
                            if (type != null)
                            {
                                if (!AppendsItems(type)) return false;
                                // Items already of the type, with no project defaults for it, are what converting them gives.
                                if (!TypeDefaults.NoneNow(module) || !AlreadyItems(type, items))
                                {
                                    try
                                    {
                                        items = Shapes.Convert(interpreter, items, type, "$" + name, this, module) as List<object>;
                                    }
                                    catch (KScriptException)
                                    {
                                        return false;
                                    }
                                    if (items == null) return false;
                                }
                            }
                            appended = ScopeVariables.Appended(stored, items);
                            break;
                        }
                        case ScopeVariables.OwnedText or string:
                        {
                            if (type != null && type != "string") return false;
                            if (ScopeVariables.TextOf(value) is string more) appended = ScopeVariables.AppendedText(stored, more);
                            break;
                        }
                    }
                    if (appended == null) return false;
                    if (!ReferenceEquals(appended, stored)) s.vars[name] = appended;
                    return true;
                }
            }
            return false;
        }

        // Appending one item from a compiled loop needs no temporary list when the variable
        // still owns its list and the item requires no conversion. TryAppend handles other cases.
        internal bool TryAppendItem(string name, object item, Module module)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                if (!s.vars.ContainsKey(name)) continue;
                lock (s.vars)
                {
                    if (!s.vars.TryGetStored(name, out object stored) || stored is not ScopeVariables.OwnedList { Shared: false } owned) return false;
                    if (s.constants != null && s.constants.Contains(name)) return false;
                    if (s.types != null && s.types.TryGetValue(name, out string type)
                        && (!TypeDefaults.NoneNow(module) || !AlreadyItem(type, item))) return false;
                    var list = owned.List;
                    if (list.Count >= Interpreter.MaxJoinedItems) return false;
                    list.Add(item);
                    return true;
                }
            }
            return false;
        }

        // A declared list whose items convert one at a time, so the new ones can be converted on their own:
        // int[], string[], ... (a list of a refinement type links its items to their neighbours, so it doesn't).
        private static bool AppendsItems(string type) => type is "int[]" or "float[]" or "number[]" or "string[]" or "bool[]";

        private static bool AlreadyItems(string type, List<object> items)
        {
            if (items.Count == 1) return AlreadyItem(type, items[0]);
            foreach (object item in items)
            {
                if (!AlreadyItem(type, item)) return false;
            }
            return true;
        }

        /// <summary>
        /// Whether <paramref name="item"/> is already an item of the list type <paramref name="type"/> (bool[], string[],
        /// number[] or int[]), which converting it would give back as it is when the project sets no defaults for it.
        /// </summary>
        internal static bool AlreadyItem(string type, object item) => type switch
        {
            "bool[]" => item is bool,
            "string[]" => item is string,
            "number[]" => item is double d && double.IsFinite(d),
            "int[]" => item is double w && Math.Abs(w) < WholeNumbers.SafeLimit && (long)w == w,
            _ => false,
        };

        public bool IsConst(string name)
        {
            for (Scope s = this; s != null; s = s.Parent)
            {
                // Reading the names takes no lock (see ScopeVariables); a scope with no consts needs none either, as
                // Declare records a const before its name can be seen.
                if (!s.vars.ContainsKey(name)) continue;
                if (Volatile.Read(ref s.constants) == null) return false;
                lock (s.vars)
                {
                    if (s.vars.ContainsKey(name)) return s.constants != null && s.constants.Contains(name);
                }
            }
            return false;
        }

        // Caller holds vars' lock. Changing an ordinary value leaves the set of visible types alone.
        private void SetValue(string name, object value)
        {
            if (visiblePatterns != null && (visiblePatterns.Contains(name) || value is RefinedType type && type.Name == name
                || vars.TryGetStored(name, out object old) && old is RefinedType previous && previous.Name == name))
                visiblePatterns = null;
            vars[name] = value;
        }

        internal PatternLiteralScope PatternTypes()
        {
            PatternLiteralScope parent = Parent?.PatternTypes() ?? PatternLiteralScope.Empty;
            lock (vars)
            {
                if (visiblePatterns == null || inheritedPatterns != parent)
                {
                    inheritedPatterns = parent;
                    visiblePatterns = parent.With(vars);
                }
                return visiblePatterns;
            }
        }

        /// <summary>The variables declared in this scope itself.</summary>
        public IReadOnlyList<KeyValuePair<string, object>> OwnVariables
        {
            get
            {
                // A name with a space (the loop item .name reads) can't be written, so it isn't listed.
                lock (vars) return vars.Where(entry => !entry.Key.Contains(' ')).Select(entry => entry.Value is FieldBinding binding
                    ? new KeyValuePair<string, object>(entry.Key, binding.Value) : entry).ToList();
            }
        }

        /// <summary>Every visible variable name, innermost first.</summary>
        public IEnumerable<string> Names()
        {
            var seen = new HashSet<string>();
            for (Scope s = this; s != null; s = s.Parent)
            {
                List<string> keys;
                lock (s.vars) keys = s.vars.Keys.ToList();
                foreach (string k in keys)
                {
                    if (!k.Contains(' ') && seen.Add(k)) yield return k;
                }
            }
        }
    }
}
