using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace KScript.Runtime
{
    /// <summary>
    /// What a script's packages give it, by name: elements, commands, methods, fields, variables and echo formats.
    /// <para>
    /// Two scripts that import the same packages in the same order get the same tables, so the tables are made once
    /// and shared: each set of tables remembers the set that importing one more package leads to (see
    /// <see cref="With"/>). A server makes a module for every page, layout and component of every request, and
    /// copying a few thousand names into each one was a sixth of a small page's time.
    /// </para>
    /// <para>
    /// Shared tables are never changed. A module that needs names no package gave it (see
    /// <see cref="Module.OwnTables"/>) takes a copy of its own first.
    /// </para>
    /// </summary>
    internal sealed class PackageTables
    {
        public readonly Dictionary<string, ElementDefinition> Elements;

        private sealed class Bindings
        {
            public readonly Dictionary<string, CommandDefinition> Commands;
            public readonly Dictionary<string, MethodDefinition> Methods;
            public readonly Dictionary<string, ValueFieldDefinition> Fields;

            public Bindings(Bindings from, bool commandsOnly = false)
            {
                Commands = from == null ? new(StringComparer.Ordinal) : new(from.Commands, StringComparer.Ordinal);
                if (commandsOnly)
                {
                    Methods = from.Methods;
                    Fields = from.Fields;
                }
                else
                {
                    Methods = from == null ? new(StringComparer.Ordinal) : new(from.Methods, StringComparer.Ordinal);
                    Fields = from == null ? new(StringComparer.Ordinal) : new(from.Fields, StringComparer.Ordinal);
                }
            }
        }

        private Bindings bindings;
        private object bindingGate;
        private readonly CorePackage core;
        private Bindings Registered => System.Threading.Volatile.Read(ref bindings) ?? LoadCoreBindings();

        public Dictionary<string, CommandDefinition> Commands => Registered.Commands;
        public Dictionary<string, MethodDefinition> Methods => Registered.Methods;

        // Along a module's import chain, replacing a method invalidates call sites
        // even when the number of methods stays the same. Copies retain the version.
        public int MethodVersion { get; private set; }

        public Dictionary<string, ValueFieldDefinition> Fields => Registered.Fields;
        public readonly Dictionary<string, VariableDefinition> Variables;
        public readonly Dictionary<string, EchoFormatter> EchoFormats;

        // Null for a module's own copy, which leads nowhere.
        private readonly ConcurrentDictionary<(KScriptPackage Package, bool Commands), PackageTables> next;

        /// <summary>The tables of a script with no packages yet: where every registry's shared tables start.</summary>
        public PackageTables() : this(null, shared: true) { }

        private PackageTables(PackageTables from, bool shared, bool commandsOnly = false)
        {
            bindings = new Bindings(from?.Registered, commandsOnly);
            MethodVersion = from?.MethodVersion ?? 0;
            if (commandsOnly)
            {
                // Both snapshots are shared and immutable. Adding commands leaves the other names intact.
                Elements = from.Elements;
                Variables = from.Variables;
                EchoFormats = from.EchoFormats;
            }
            else
            {
                Elements = from == null ? new(StringComparer.Ordinal) : new(from.Elements, StringComparer.Ordinal);
                Variables = from == null ? new(StringComparer.Ordinal) : new(from.Variables, StringComparer.Ordinal);
                EchoFormats = from == null ? new(StringComparer.OrdinalIgnoreCase) : new(from.EchoFormats, StringComparer.OrdinalIgnoreCase);
            }
            if (shared) next = new();
        }

        internal PackageTables(CorePackage core)
        {
            Elements = new(StringComparer.Ordinal);
            Variables = new(StringComparer.Ordinal);
            EchoFormats = new(StringComparer.OrdinalIgnoreCase);
            next = new();
            core.AddStatementsTo(this);
            this.core = core;
            MethodVersion = 1;
        }

        // Register core before a host package can inspect it or override any of its bindings.
        internal void PrepareForImport()
        {
            if (core != null) _ = Registered;
        }

        private Bindings LoadCoreBindings() =>
            System.Threading.LazyInitializer.EnsureInitialized(ref bindings, ref bindingGate, () =>
            {
                var result = new Bindings(null);
                foreach (var c in core.Commands) result.Commands.Add(c.Key, c.Value);
                foreach (var m in core.Methods) result.Methods.Add(m.Receiver + ":" + m.Name, m);
                foreach (var f in core.Fields) result.Fields.Add(f.Receiver + ":" + f.Name, f);
                return result;
            });

        /// <summary>True while other modules may be reading these tables.</summary>
        public bool Shared => next != null;

        /// <summary>A copy only its module reads, which that module may add to.</summary>
        public PackageTables Own() => new PackageTables(this, shared: false);

        /// <summary>
        /// These tables with <paramref name="package"/>'s names added: its commands (what a script calls without an
        /// alias) when <paramref name="commands"/> is true, everything else when it is false. Shared tables answer
        /// with shared tables, made the first time they are asked; a module's own copy is added to and answers itself.
        /// </summary>
        public PackageTables With(KScriptPackage package, bool commands)
        {
            if (next == null)
            {
                Add(package, commands);
                return this;
            }
            if (next.TryGetValue((package, commands), out PackageTables known)) return known;
            var made = new PackageTables(this, shared: true, commandsOnly: commands);
            made.Add(package, commands);
            return next.GetOrAdd((package, commands), made);
        }

        private void Add(KScriptPackage package, bool commands)
        {
            if (commands)
            {
                foreach (var c in package.Commands) Commands[c.Key] = c.Value;
                return;
            }
            foreach (var e in package.Elements) Elements[e.Key] = e.Value;
            foreach (MethodDefinition m in package.Methods) Methods[m.Receiver + ":" + m.Name] = m;
            if (package.Methods.Count != 0) MethodVersion++;
            foreach (ValueFieldDefinition f in package.Fields) Fields[f.Receiver + ":" + f.Name] = f;
            foreach (var v in package.Variables) Variables[v.Key] = v.Value;
            foreach (var f in package.EchoFormats) EchoFormats[f.Key] = f.Value;
        }
    }
}
