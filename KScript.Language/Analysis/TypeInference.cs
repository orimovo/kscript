using KScript.Metadata;
using KScript.Language.Catalog;
using KScript.Syntax;
using KScript.Syntax.Grammar;
using KScript.Syntax.Text;
using KScript.Syntax.Markup;

namespace KScript.Language.Analysis
{
    /// <summary>Works out the shape of an expression's value from the source (literals, declarations, return types).</summary>
    public sealed class TypeInference
    {
        private static readonly HashSet<string> SameShapeListMethods = new HashSet<string> { "eager", "filter", "reject", "each", "sort", "reverse", "slice", "unique", "push", "take", "skip", "only", "without",
            "common", "take_while", "skip_while", "difference", "intersect", "union", "rotate", "prepend", "insert", "remove", "remove_at", "replace_at" };

        /// <summary>List methods that give lists of the receiver's items: [1, 2, 3]->combinations(2) is a number[][].</summary>
        private static readonly HashSet<string> ListOfListMethods = new HashSet<string> { "combinations", "permutations", "chunk", "window", "split" };
        private static readonly HashSet<string> ItemListMethods = new HashSet<string> { "first", "last", "find", "max", "min", "pop", "latest" };

        /// <summary>Map methods that give a map holding the same kind of values: ->filter(), ->sort(), ->set().</summary>
        private static readonly HashSet<string> SameShapeMapMethods = new HashSet<string> { "filter", "reject", "sort", "map_keys", "set", "remove", "merge", "pick", "omit" };

        /// <summary>
        /// What ->reduce(fn(total, item), initial) gives: a total like its initial value (<c>Tally()</c>), else what the
        /// function returns, else (with no initial, when the first item is the first total) an item. Null when unknown.
        /// </summary>
        private TypeShape ReducedShape(TypeShape receiver, IReadOnlyList<ArgumentNode> args, ExpressionRegion region)
        {
            ArgumentNode initial = args.FirstOrDefault(a => a.Name == "initial") ?? args.Where(a => a.Name == null).Skip(1).FirstOrDefault();
            if (initial?.Value != null && Infer(initial.Value, region) is { Type: not KType.Any and not KType.Null } start)
            {
                return start;
            }
            if (args.FirstOrDefault(a => a.Name == null)?.Value is LambdaNode combine && LambdaResult(combine, region) is { Type: not KType.Any } combined)
            {
                return combined;
            }
            return initial == null && receiver.Type != KType.Map && receiver.Element is { Type: not KType.Any } item ? item : null;
        }

        /// <summary>A list like <paramref name="receiver"/>: its own items, without a refinement's methods.</summary>
        private static TypeShape ItemsOf(TypeShape receiver) =>
            receiver.RefinementBase ?? (receiver.Element == null ? new TypeShape(KType.List) : new TypeShape(KType.List) { Element = receiver.Element });

        /// <summary>
        /// A variable's written type, keeping the items its value is known to hold when the type names no items:
        /// <c>$ties: list = $sums->map(...)</c> is still a list of Sum, and <c>$lines: map = ...->group_by(...)</c> a map of
        /// those lists. A type that says what its items are (<c>Sum[]</c>) is kept as written.
        /// </summary>
        internal static TypeShape KeepItems(TypeShape declared, TypeShape value)
        {
            if (declared == null || value?.Element == null || declared.Element != null || declared.IsFrozen || declared.Type != value.Type
                || declared.Type is not (KType.List or KType.Map or KType.Set) || declared.Fields.Count > 0 || value.Fields.Count > 0)
            {
                return declared;
            }
            declared.Element = value.Element;
            return declared;
        }

        private readonly LanguageCatalog catalog;
        private readonly DocumentAnalysis result;

        public TypeInference(LanguageCatalog catalog, DocumentAnalysis analysis)
        {
            this.catalog = catalog ?? LanguageCatalog.Default;
            result = analysis;
        }

        private TypeShape InferCommand(CommandCallNode c, ExpressionRegion region, bool reference)
        {
            Symbol fn = FunctionNamed(c.Name, region.Source.ToSource(c.NameSpan.Start));
            if (fn != null)
            {
                if (!reference && GenericReturn(fn, c, region) is TypeShape filledIn) return filledIn;
                return reference ? new TypeShape(KType.Fn) : fn.ReturnShape;
            }
            CallableInfo command = catalog.GetCommand(c.Name);
            if (command == null)
            {
                return TypeShape.Unknown;
            }
            if (reference) return new TypeShape(KType.Fn);
            TypeShape json = null;
            string readFormat = command.Name == "read" ? ReadFormat(c) : null;
            if (readFormat is string format)
            {
                // @read('people.json') is JSON, @read('notes.txt') text and @read('todo.txt', as: lines) a list.
                if (format == "json" && c.Arguments.Count > 0 && c.Arguments[0].Value is LiteralNode { Kind: LiteralKind.String } file) json = result.JsonFileShape(file.Value);
                TypeShape read = InferReadShape(c, region, command, format);
                if (read != null) return read;
            }
            if (MappedShape(command, c.Arguments, 0, json, region) is TypeShape mapped)
            {
                return command.ReturnType == KType.List && mapped.Type != KType.List
                    ? new TypeShape(KType.List) { Element = mapped } : mapped;
            }
            if (json != null)
            {
                return json;
            }
            return InferCommandResult(c, region, command);
        }

        private TypeShape InferCommandResult(CommandCallNode c, ExpressionRegion region, CallableInfo command)
        {
            if (command.Name == KScript.Runtime.Injection.Command && c.Arguments.FirstOrDefault(a => a.Name == null || a.Name == "model")?.Value is ExprNode injected
                && Infer(injected, region) is { Kind: KType.Model, Instance: TypeShape record })
            {
                // @inject(Post) is a Post.
                return record;
            }
            if (DataTables.IsDb(command))
            {
                // @db('users') is a query on the table, whose rows are maps with its columns; @db() and
                // @db(connection: reports) are the database.
                if (DataTables.TableArgument(c.Arguments) is not ArgumentNode table) return new TypeShape(KType.Database);
                string name = DataTables.TableName(table);
                return new TypeShape(KType.Query) { Name = name, Instance = DataTables.Row(result, name, region.Source.ToSource(c.Span.Start)) };
            }
            if (command.ReturnShape != null && ShapeText.Parse(command.ReturnShape) is TypeShape described)
            {
                // The package says what fields the result has: @user() is { id, email, ... }.
                var fields = described.Type == KType.List ? described.Element?.Fields : described.Fields;
                var parameters = command.Signatures.FirstOrDefault()?.Parameters ?? Array.Empty<ParameterInfo>();
                for (int i = 0; i < parameters.Count && fields != null; i++)
                {
                    var parameter = parameters[i];
                    if (parameter.ResultField == null) continue;
                    ExprNode value = c.Arguments.FirstOrDefault(argument => argument.Name == parameter.Name)?.Value
                        ?? (i < c.Arguments.Count && c.Arguments[i].Name == null ? c.Arguments[i].Value : null);
                    if (value != null && Infer(value, region).Instance is TypeShape supplied)
                        fields[parameter.ResultField] = new FieldInfo(parameter.ResultField, supplied, null);
                }
                return described;
            }
            TypeShape shape = new TypeShape(command.ReturnType);
            if (command.Name == "files")
            {
                shape.Element = new TypeShape(KType.File);
            }
            return shape;
        }

        private TypeShape InferReadShape(CommandCallNode c, ExpressionRegion region, CallableInfo command, string format)
        {
            return format switch
            {
                "text" => new TypeShape(KType.String),
                "lines" => new TypeShape(KType.List) { Element = new TypeShape(KType.String) },
                "csv" => MappedShape(command, c.Arguments, 0, null, region) is TypeShape row
                    ? (row.Type == KType.List ? row : new TypeShape(KType.List) { Element = row })
                    : new TypeShape(KType.List),
                "env" => new TypeShape(KType.Map),
                "bytes" => new TypeShape("base64"),
                _ => null,
            };
        }

        private static TextSpan VariableNameSpan(VariableNode v, ExpressionRegion region) => region.Source.ToSource(v.NameSpan);

        /// <summary>
        /// What a function gives back: its expression's type, or for a block function (<c>fn(n) { ... }</c>) the type of
        /// the first of its own <c>return</c> values the editor can tell.
        /// </summary>
        public TypeShape LambdaResult(LambdaNode lambda, ExpressionRegion region)
        {
            return lambda.Body is FunctionBlockNode block ? BlockResult(block, region) : Infer(lambda.Body, region);
        }

        /// <summary>What a block of statements gives (<c>fn(n) { ... }</c>, <c>_ =&gt; { ... }</c>): the type of the first of its own <c>return</c> values the editor can tell.</summary>
        private TypeShape BlockResult(FunctionBlockNode block, ExpressionRegion region)
        {
            MarkupElement body = result.Markup.FunctionBlockAt(region.Source.ToSource(block.Span.Start));
            if (body == null) return TypeShape.Unknown;
            foreach (ExpressionRegion returned in result.Regions.Where(r => r.Element is { Name: "return" } e && r.Attribute?.Name == "value"
                && ReferenceEquals(e.Ancestors().FirstOrDefault(a => a.Name == "fn"), body) && r.Parse?.Root != null))
            {
                TypeShape shape = Infer(returned.Parse.Root, returned);
                if (shape.Type != KType.Any) return shape;
            }
            return TypeShape.Unknown;
        }

        /// <summary>The shape of an expression's value, as far as it can be told from the source.</summary>
        public TypeShape Infer(ExprNode node, ExpressionRegion region)
        {
            if (node is IdentifierNode or BinaryNode && result.MoneyLiterals.ContainsKey(region.Source.ToSource(node.Span)))
                return new TypeShape("money");
            switch (node)
            {
                case CastNode cast:
                    return InferCast(cast, region);
                case LiteralNode lit:
                    return InferLiteral(lit);
                case ListNode list:
                    return InferList(list, region);
                case MapNode map:
                    return InferMap(map, region);
                case RangeNode range:
                    // $monday..$friday step 1d: a native type declares ranges of its values, or of dates by its steps.
                    return NativeRange(range, region) is NativeOperatorInfo nativeRange
                        ? ShapeOfTypeName(nativeRange.Result)
                        : new TypeShape(KType.List) { Element = new TypeShape(KType.Number) };

                case LambdaNode lambda:
                    return InferLambda(lambda, region);

                case VariableNode v:
                {
                    TextSpan span = VariableNameSpan(v, region);
                    return result.RootScope.Innermost(span.Start).Lookup(v.Name, span.Start)?.Shape ?? TypeShape.Unknown;
                }

                case CallNode call:
                    return InferCall(call, region);
                case IdentifierNode id:
                    return InferIdentifier(id, region);
                case BinaryNode or MemberNode when result.PatternLiteralWords.TryGetValue(region.Source.ToSource(node.Span), out Symbol wordType):
                    // my-post, 1.4.2: words a pattern type reads.
                    return wordType.Shape.Instance;

                case MemberNode member:
                    return InferMember(member, region);
                case IndexNode index:
                    return InferIndex(index, region);
                case CommandCallNode c:
                    return InferCommand(c, region, reference: c.ArgumentList == null);

                case MethodCallNode method:
                    return InferMethodCall(method, region);
                case PipeNode pipe:
                    return InferPipe(pipe, region);
                case UnaryNode unary:
                    return InferUnary(unary, region);
                case ChainNode:
                    return new TypeShape(KType.Bool);
                case BinaryNode binary:
                    return InferBinary(binary, region);
                default:
                    return InferBranchResult(node, region);
            }
        }

        private TypeShape InferLambda(LambdaNode lambda, ExpressionRegion region)
        {
            if (lambda.DotName == null) return new TypeShape(KType.Fn) { Arity = lambda.Parameters.Count };
            // .red for NoteColor is that enum's value; .title in a method is the record's field.
            if (!result.DotShapes.TryGetValue(lambda, out TypeShape dotShape)) return TypeShape.Unknown;
            return dotShape ?? Infer(ExpressionParser.DotMethodCalls(lambda.Body), region);
        }

        private TypeShape InferBranchResult(ExprNode node, ExpressionRegion region)
        {
            switch (node)
            {
                case MatchNode match:
                    return InferMatch(match, region);
                case TryEachNode tryEach:
                    return InferTryEach(tryEach, region);
                case ConditionalNode cond:
                    return InferConditional(cond, region);
                case FunctionBlockNode armBlock:
                    return BlockResult(armBlock, region);

                case CatchExpressionNode attempt:
                    return Analyzer.Unify(new[] { Infer(attempt.Protected, region), Infer(attempt.Fallback, region) });

                default:
                    return TypeShape.Unknown;
            }
        }

        private TypeShape InferCast(CastNode cast, ExpressionRegion region)
        {
            if (cast.TypeName != KType.Set)
                return TypeNamed(cast.TypeName, region.Source.ToSource(cast.TypeSpan.Start)) ?? TypeShape.Unknown;

            // $line->chars() as set: a set of what the list held.
            TypeShape items = Infer(cast.Value, region);
            return new TypeShape(KType.Set) { Element = items.Type is KType.List or KType.Set ? items.Element : null };
        }

        private static TypeShape InferLiteral(LiteralNode lit)
        {
            return new TypeShape(lit.Kind == LiteralKind.String ? StringBlock.ValueType(lit.FenceTag) : LiteralKinds.TypeName(lit.Kind))
            {
                // 'abc' is known not to be a number, so it has no ->round(): '42' does, as at run time.
                NotNumber = lit.Kind == LiteralKind.String && lit.FenceTag == null && lit.Template == null && !KScript.Syntax.Text.NumberText.IsNumber(lit.Value),
                Element = lit.Kind == LiteralKind.String && lit.Template == null && StringBlock.ValueType(lit.FenceTag) == KType.Csv ? CsvRow(lit.Value) : null,
            };
        }

        private TypeShape InferList(ListNode list, ExpressionRegion region)
        {
            var shape = new TypeShape(KType.List);
            if (list.Items.Count == 0) return shape;

            var items = new List<TypeShape>(list.Items.Count);
            foreach (ExprNode item in list.Items) items.Add(Infer(item, region));

            TypeShape first = items[0];
            if (first.RefinementBase != null)
            {
                shape.Element = Analyzer.Unify(items);
            }
            else if (first.Name != null && items.All(item => item.Name == first.Name && item.Type == first.Type))
            {
                // Records of one type keep their methods.
                shape.Element = first;
            }
            else if (first.Type == KType.Map)
            {
                var merged = new TypeShape(KType.Map);
                foreach (TypeShape item in items)
                    foreach (KeyValuePair<string, FieldInfo> field in item.Fields)
                        merged.Fields.TryAdd(field.Key, field.Value);
                shape.Element = merged;
            }
            else
            {
                shape.Element = items.All(item => item.Type == first.Type) ? first : TypeShape.Unknown;
            }
            return shape;
        }

        private TypeShape InferMap(MapNode map, ExpressionRegion region)
        {
            TypeShape shape = new TypeShape(KType.Map);
            // A computed key ({ [$name]: 1 }) isn't known until the map is made, so only written keys are fields.
            foreach (MapEntryNode entry in map.Entries.Where(entry => entry.KeyExpr == null))
            {
                shape.Fields.TryAdd(entry.Key, new FieldInfo(entry.Key, Infer(entry.Value, region), region.Source.ToSource(entry.KeySpan)));
            }
            return shape;
        }

        private TypeShape InferCall(CallNode call, ExpressionRegion region)
        {
            if (call.Callee is not IdentifierNode name) return TypeShape.Unknown;
            if (ErrorTypeNamed(name, region) is TypeShape errorType)
                return errorType.Instance ?? BuiltInErrorValue(name.Name, call, region);
            if (JobTypeNamed(name, region) is TypeShape jobType)
                return jobType.Instance ?? new TypeShape(KType.Job) { Name = name.Name };
            if (TypeSymbolNamed(name, region) is not Symbol made) return TypeShape.Unknown;

            // Repo($data) makes a record (a list of them from a list); Size('small') and Age(7) check a value.
            if (made.EnumValues != null) return new TypeShape(KType.String);
            TypeShape instance = made.Shape.Instance;
            if (instance == null) return TypeShape.Unknown;
            ArgumentNode first = call.Arguments.FirstOrDefault(a => a.Name == null);
            return first != null && Infer(first.Value, region).Type == KType.List && instance.Type == KType.Map && instance.RefinementBase == null
                ? new TypeShape(KType.List) { Element = instance } : instance;
        }

        private TypeShape InferIdentifier(IdentifierNode id, ExpressionRegion region)
        {
            if (ErrorTypeNamed(id, region) is TypeShape errorType) return errorType;
            if (TypeSymbolNamed(id, region) is Symbol named) return named.Shape;
            return result.PatternLiteralTypes.TryGetValue(region.Source.ToSource(id.Span.Start), out Symbol literalType)
                ? literalType.Shape.Instance : TypeShape.Unknown;
        }

        private TypeShape InferMember(MemberNode member, ExpressionRegion region)
        {
            if (member.Target is IdentifierNode owner)
            {
                int ownerAt = region.Source.ToSource(owner.Span.Start);
                if (result.RootScope.Innermost(ownerAt).Lookup(owner.Name, ownerAt) is { EnumValues: List<string> values } enumSymbol
                    && values.Contains(member.Name, StringComparer.Ordinal))
                    return EnumMember(enumSymbol);
            }

            TypeShape target = Infer(member.Target, region);
            if (target.Fields.TryGetValue(member.Name, out FieldInfo f)) return f.Shape;
            // A field the value's type has: $response.status, $date.year.
            return (catalog.GetField(target.Kind, member.Name) ?? catalog.GetField(target.Type, member.Name)) is ValueFieldInfo builtIn && builtIn.Type is not (null or KType.Any)
                ? new TypeShape(builtIn.Type) { Declared = true }
                : TypeShape.Unknown;
        }

        private TypeShape InferIndex(IndexNode index, ExpressionRegion region)
        {
            TypeShape target = Infer(index.Target, region);
            if (target.Type == KType.List)
            {
                return target.Element ?? TypeShape.Unknown;
            }
            if (target.Type == KType.Map && index.Index is LiteralNode key && target.Fields.TryGetValue(key.Value, out FieldInfo f))
            {
                return f.Shape;
            }
            // $lines[$name] in a map whose values are all of one kind (from ->group_by()): one of those values.
            if (target.Type == KType.Map && target.Fields.Count == 0 && target.Element != null)
            {
                return target.Element;
            }
            return TypeShape.Unknown;
        }

        private TypeShape InferMethodCall(MethodCallNode m, ExpressionRegion region)
        {
            TypeShape receiver = Infer(m.Target, region);
            // ->map(fn(p) => $p.name) keeps the container and replaces its item type.
            if (receiver.Type is KType.List or KType.Sequence && m.Name == "map" && m.Arguments.Count == 1 && m.Arguments[0].Value is LambdaNode lambda)
            {
                TypeShape item = LambdaResult(lambda, region);
                return new TypeShape(receiver.Type) { Element = item.Type == KType.Any ? null : item };
            }
            // ->flat_map(fn(p) => $p->skip(1)) spreads each result list: a list of its items.
            if (receiver.Type == KType.List && m.Name == "flat_map" && m.Arguments.FirstOrDefault(a => a.Name == null)?.Value is LambdaNode spread)
            {
                TypeShape each = LambdaResult(spread, region);
                TypeShape item = each.Type == KType.List ? each.Element : each;
                return item == null || item.Type == KType.Any ? new TypeShape(KType.List) : new TypeShape(KType.List) { Element = item };
            }
            // A map's ->map(fn(value) => ...) keeps its keys; each value is whatever the function returns.
            if (receiver.Type == KType.Map && receiver.Fields.Count == 0 && m.Name == "map" && m.Arguments.FirstOrDefault(a => a.Name == null)?.Value is LambdaNode mapValues)
            {
                TypeShape value = LambdaResult(mapValues, region);
                return value.Type == KType.Any ? new TypeShape(KType.Map) : new TypeShape(KType.Map) { Element = value };
            }
            return InferMethod(m.Name, receiver, m.Arguments, region);
        }

        private TypeShape InferPipe(PipeNode pipe, ExpressionRegion region)
        {
            TypeShape left = Infer(pipe.Left, region);
            switch (pipe.Right)
            {
                case CallNode call when call.Callee is IdentifierNode id:
                    if (FunctionNamed(id.Name, region.Source.ToSource(id.Span.Start)) is Symbol piped)
                    {
                        return piped.ReturnShape;
                    }
                    return InferMethod(id.Name, left, call.Arguments, region);
                case CommandCallNode command:
                    return InferCommand(command, region, reference: false);
                default:
                    return TypeShape.Unknown;
            }
        }

        private TypeShape InferUnary(UnaryNode unary, ExpressionRegion region)
        {
            if (unary.Operator == "-" && result.DeclaredMethod(Infer(unary.Operand, region), CodeParser.NegateKey) is Symbol negate
                && negate.DeclaringElement?.GetAttribute("operator") != null)
            {
                return negate.ReturnShape; // operator -(): Point
            }
            if (unary.Operator == "-" && NativeNegation(Infer(unary.Operand, region)) is NativeOperatorInfo negation)
            {
                return ShapeOfTypeName(negation.Result); // -1h is a duration
            }
            return unary.Operator == "not" ? new TypeShape(KType.Bool) : new TypeShape(KType.Number);
        }

        private TypeShape InferBinary(BinaryNode binary, ExpressionRegion region)
        {
            if (binary.Operator is "==" or "!=" or "===" or "!==" or "<" or "<=" or ">" or ">=" or "and" or "or")
                return new TypeShape(KType.Bool);

            // Each side once, even in a long chain of additions.
            TypeShape left = Infer(binary.Left, region);
            if (binary.Operator == "??")
                return left.Type == KType.Any || left.Type == KType.Null ? Infer(binary.Right, region) : left;
            TypeShape right = Infer(binary.Right, region);
            // operator +(other: Point): Point in a type: $a + $b gives what the left record's operator returns.
            if (result.DeclaredMethod(left, binary.Operator) is Symbol own && own.DeclaringElement?.GetAttribute("operator") != null)
            {
                return own.ReturnShape;
            }
            if (NativeBinary(binary.Operator, left, right) is NativeOperatorInfo native)
            {
                // 1h + 30m is a duration, @now() + 1h a date, 1h / 15m a number: as the native type declares.
                return ShapeOfTypeName(native.Result);
            }
            return InferBuiltInBinary(binary, left, right, region);
        }

        private TypeShape InferBuiltInBinary(BinaryNode binary, TypeShape l, TypeShape r, ExpressionRegion region)
        {
            switch (binary.Operator)
            {
                case "in":
                    return new TypeShape(KType.Bool);
                case "+" or "-" when l.Type == KType.Graph:
                    // $roads + $ferries and $map - ['Leeds'] are graphs of the left side's kind.
                    return l;
                case "+" or "-" when l.Type == KType.Set:
                    // $mine + $yours and $colours - ['?'] are sets of the left side's items.
                    return l.Declared ? new TypeShape(KType.Set) { Element = l.Element } : l;
                case "+":
                    if (l.Type == KType.String || r.Type == KType.String)
                    {
                        return new TypeShape(KType.String);
                    }
                    if (l.Type == KType.List)
                    {
                        return l;
                    }
                    return l.Type == KType.Number && r.Type == KType.Number ? new TypeShape(KType.Number) : TypeShape.Unknown;
                case "-" when l.Type == KType.Date && r.Type == KType.Date:
                    // $finish - $start is the time between them (Interpreter: a duration).
                    return ShapeOfTypeName("duration");
                case "*" when l.Type == KType.String:
                    // 'ab' * 3 repeats the text.
                    return new TypeShape(KType.String);
                default:
                    // dd-MM-yyyy is unquoted text, not a sum: a bare word in the arithmetic leaves the type unknown.
                    return NativeTypes.IsNative(OperandType(l)) || NativeTypes.IsNative(OperandType(r)) || IsBareWord(binary.Left, region) || IsBareWord(binary.Right, region)
                        ? TypeShape.Unknown : new TypeShape(KType.Number);
            }
        }

        private TypeShape InferMatch(MatchNode match, ExpressionRegion region)
        {
            return Analyzer.Unify(match.Arms.Select(a => Infer(a.Result, region)));
        }

        private TypeShape InferTryEach(TryEachNode tryEach, ExpressionRegion region)
        {
            // What the first item that fits gives back: a value of a type it names (a function's result isn't known here).
            return Analyzer.Unify(tryEach.Items.Select(item => Infer(item, region) is { Type: KType.Type, Instance: not null } made ? made.Instance : TypeShape.Unknown)
                .Concat(tryEach.Fallback != null ? new[] { Infer(tryEach.Fallback, region) } : Array.Empty<TypeShape>()));
        }

        private TypeShape InferConditional(ConditionalNode cond, ExpressionRegion region)
        {
            // A side that throws never gives a value: $ok ? $value : throw "..." is $value's type.
            if (cond.WhenFalse is ThrowNode) return Infer(cond.WhenTrue, region);
            if (cond.WhenTrue is ThrowNode) return Infer(cond.WhenFalse, region);
            TypeShape a = Infer(cond.WhenTrue, region);
            TypeShape b = Infer(cond.WhenFalse, region);
            return a.Type == b.Type ? a : TypeShape.Unknown;
        }

        /// <summary>
        /// The type name an operator side is declared with (number, string, date, list, map or a native type's name
        /// such as duration), or null when the shape doesn't say.
        /// </summary>
        internal static string OperandType(TypeShape shape) => shape?.Type switch
        {
            null => null,
            "int" or "float" or KType.Number => KType.Number,
            KType.String or KType.Bool or KType.Date or KType.List or KType.Map => shape.Type,
            string t when NativeTypes.IsNative(t) => t,
            _ => null,
        };

        /// <summary>The shape a declared result type names: <c>duration</c>, or <c>date[]</c> for a list of dates.</summary>
        internal static TypeShape ShapeOfTypeName(string type) =>
            type.EndsWith("[]", StringComparison.Ordinal)
                ? new TypeShape(KType.List) { Element = ShapeOfTypeName(type[..^2]) }
                : new TypeShape(type == "list" ? KType.List : type);

        /// <summary>
        /// The operator a native type declares for this <c>left op right</c>, or null. When one side's type isn't known,
        /// the other side's declarations are used if they all give the same result ($d * $n is a duration either way).
        /// </summary>
        internal static NativeOperatorInfo NativeBinary(string op, TypeShape leftShape, TypeShape rightShape)
        {
            if (!IsNativeOperator(op))
            {
                return null;
            }
            string left = OperandType(leftShape);
            string right = OperandType(rightShape);
            if (!NativeTypes.IsNative(left) && !NativeTypes.IsNative(right))
            {
                return null;
            }
            if (left != null && right != null)
            {
                return NativeTypes.Operator(op, left, right);
            }
            string known = left ?? right;
            List<NativeOperatorInfo> options = NativeTypes.OperatorsFor(op, known)
                .Where(o => o.Left != null && (left != null ? o.Left == left : o.Right == right)).ToList();
            return options.Count > 0 && options.All(o => o.Result == options[0].Result) ? options[0] : null;
        }

        /// <summary>The operators a native type can declare: the arithmetic ones and in.</summary>
        internal static bool IsNativeOperator(string op) => OperatorTable.IsArithmetic(op) || op == "in";

        /// <summary>Unary - as the operand's native type declares it, or null.</summary>
        internal static NativeOperatorInfo NativeNegation(TypeShape operand)
        {
            string type = OperandType(operand);
            return NativeTypes.IsNative(type) ? NativeTypes.OperatorsFor("-", type).FirstOrDefault(o => o.Left == null && o.Right == type) : null;
        }

        /// <summary>The range a native type declares for the range's values (text at the start takes the end's type), or null.</summary>
        internal NativeOperatorInfo NativeRange(RangeNode range, ExpressionRegion region)
        {
            string type = OperandType(Infer(range.Start, region));
            if (type is null or KType.String)
            {
                type = OperandType(Infer(range.End, region));
            }
            return type is null or KType.Number ? null : NativeTypes.All.SelectMany(t => t.Operators).FirstOrDefault(o => o.Operator == ".." && o.Left == type);
        }

        /// <summary>What a for loop over a native value gives, or null when the shape isn't a native type that can be walked.</summary>
        internal static TypeShape NativeItems(TypeShape collection) =>
            NativeTypes.Get(collection?.Type)?.Iterates is string item ? ShapeOfTypeName(item) : null;

        /// <summary>A word that isn't a variable, function or type here, or arithmetic that already has one.</summary>
        private bool IsBareWord(ExprNode node, ExpressionRegion region)
        {
            switch (node)
            {
                case IdentifierNode id:
                {
                    int offset = region.Source.ToSource(id.Span.Start);
                    return !result.MoneyLiterals.ContainsKey(region.Source.ToSource(id.Span))
                        && !result.PatternLiteralTypes.ContainsKey(offset) && result.RootScope?.Innermost(offset).Lookup(id.Name, offset) == null;
                }
                case BinaryNode b when OperatorTable.IsArithmetic(b.Operator):
                    return IsBareWord(b.Left, region) || IsBareWord(b.Right, region);
                default:
                    return false;
            }
        }

        /// <summary>True for a symbol that is a declared type: a type, model, enum, error type or job.</summary>
        internal static bool IsTypeSymbol(Symbol symbol) =>
            symbol != null && (symbol.EnumValues != null || symbol.Shape?.Type is KType.Type or KType.ErrorType or KType.JobType);

        /// <summary>The type, model or enum a bare name means here (or null). Errors and jobs have their own rules.</summary>
        private Symbol TypeSymbolNamed(IdentifierNode id, ExpressionRegion region)
        {
            int offset = region.Source.ToSource(id.Span.Start);
            Symbol symbol = result.RootScope.Innermost(offset).Lookup(id.Name, offset);
            return symbol != null && (symbol.EnumValues != null || symbol.Shape?.Type is KType.Type or KType.JobType) ? symbol : null;
        }

        /// <summary>The job type a name means here: a declared job (or null).</summary>
        private TypeShape JobTypeNamed(IdentifierNode id, ExpressionRegion region)
        {
            int offset = region.Source.ToSource(id.Span.Start);
            Symbol symbol = result.RootScope.Innermost(offset).Lookup(id.Name, offset);
            return symbol?.Shape.Type == KType.JobType ? symbol.Shape : null;
        }

        /// <summary>The error type a bare name means here: a declared &lt;error&gt;, or a built-in such as Validation.</summary>
        /// <summary>
        /// A built-in error made as a value, <c>Validation(field: 'email', message: 'Taken')</c>: the fields every error
        /// has, the ones the type comes with, and the ones the call passes.
        /// </summary>
        private TypeShape BuiltInErrorValue(string name, CallNode call, ExpressionRegion region)
        {
            TypeShape shape = Analyzer.BaseErrorShape();
            if (KScript.Runtime.ErrorTypes.BuiltIn.TryGetValue(name, out KScript.Runtime.ErrorType type))
            {
                foreach (KScript.Runtime.ErrorField f in type.AllCarried)
                {
                    shape.Fields[f.Name] = new FieldInfo(f.Name, ShapeText.Parse(f.Type) ?? TypeShape.Unknown, null, f.Description);
                }
            }
            foreach (ArgumentNode arg in call.Arguments.Where(a => a.Name != null && !Analyzer.BaseErrorFields.Contains(a.Name)))
            {
                shape.Fields[arg.Name] = new FieldInfo(arg.Name, arg.Value == null ? TypeShape.Unknown : Infer(arg.Value, region), null);
            }
            return shape;
        }

        private TypeShape ErrorTypeNamed(IdentifierNode id, ExpressionRegion region)
        {
            int offset = region.Source.ToSource(id.Span.Start);
            Symbol symbol = result.RootScope.Innermost(offset).Lookup(id.Name, offset);
            if (symbol?.Shape.Type == KType.ErrorType)
            {
                return symbol.Shape;
            }
            return symbol == null && KScript.Runtime.ErrorTypes.BuiltIn.TryGetValue(id.Name, out KScript.Runtime.ErrorType b) && b.Name == id.Name
                ? new TypeShape(KType.ErrorType) { Name = b.Name } : null;
        }

        /// <summary>
        /// The format <c>@read()</c> reads a file in: the word given as <c>as:</c>, else the one the literal path's extension
        /// names. Null when as: is a type and the path isn't literal, or when neither is known.
        /// </summary>
        private static string ReadFormat(CommandCallNode c)
        {
            ArgumentNode given = c.Arguments.FirstOrDefault(a => a.Name == "as") ?? (c.Arguments.Count > 1 && c.Arguments[1].Name == null ? c.Arguments[1] : null);
            if (given?.Value is IdentifierNode { Name: var word } && KScript.IO.FileData.ReadFormats.Contains(word)) return word;
            ArgumentNode path = c.Arguments.FirstOrDefault(a => a.Name == "path") ?? (c.Arguments.Count > 0 && c.Arguments[0].Name == null ? c.Arguments[0] : null);
            return path?.Value is LiteralNode { Kind: LiteralKind.String, Template: null } literal ? KScript.IO.FileData.FormatOf(literal.Value) : null;
        }

        /// <summary>
        /// The result of a call with an <c>as:</c> argument (<c>->convert(from: json, as: Repo)</c>): records of that type, or a list
        /// of them when the type says so or the data is known to be a list. Null when the call has no type to map to.
        /// </summary>
        private TypeShape MappedShape(CallableInfo callable, IReadOnlyList<ArgumentNode> args, int piped, TypeShape data, ExpressionRegion region)
        {
            int index = callable?.Signatures.FirstOrDefault()?.Parameters.ToList().FindIndex(p => p.Name == "as" && p.Type == KType.Type) ?? -1;
            if (index < 0)
            {
                return null;
            }
            ArgumentNode arg = args.FirstOrDefault(a => a.Name == "as") ?? (args.Count > index - piped && index - piped >= 0 && args[index - piped].Name == null ? args[index - piped] : null);
            if (arg == null || arg.Value is IdentifierNode { Name: var word } && callable.Signatures[0].Parameters[index].TypeWords?.Contains(word) == true)
            {
                return null;
            }
            int offset = region.Source.ToSource(arg.Value.Span.Start);
            TypeShape shape = arg.Value switch
            {
                IdentifierNode id => TypeNamed(id.Name, offset),
                LiteralNode { Kind: LiteralKind.String } text => TypeNamed(text.Value, offset),
                _ => Infer(arg.Value, region) is { Type: KType.Type, Instance: TypeShape instance } ? instance : null,
            };
            if (shape != null && shape.Type == KType.Map && data?.Type == KType.List)
            {
                return new TypeShape(KType.List) { Element = shape };
            }
            return shape;
        }

        /// <summary>
        /// The shape a type written in the source stands for: <c>string</c>, <c>int</c>, <c>Repo</c>, <c>Repo[]</c>,
        /// <c>string?</c>. An &lt;enum&gt; is a string. Null when the type isn't known at <paramref name="offset"/>.
        /// </summary>
        public TypeShape TypeNamed(string text, int offset)
        {
            // set(of: string): a set whose items have the item type's shape. A plain set's items could be anything.
            if (TypeText.SetItem(text) is string setItem)
            {
                return TypeNamed(setItem, offset) is TypeShape item ? new TypeShape(KType.Set) { Element = item, Declared = true } : null;
            }
            if (TypeText.WithoutOptional((text ?? string.Empty).Trim()) == KType.Set)
            {
                return new TypeShape(KType.Set) { Declared = true };
            }
            // graph(of: City): a graph whose nodes have City's shape.
            if (TypeText.Graph(text) is TypeText.GraphOptions graphOptions)
            {
                return new TypeShape(KType.Graph)
                {
                    Element = graphOptions.Of == null ? null : TypeNamed(graphOptions.Of, offset),
                    Edge = graphOptions.Edge == null ? null : TypeNamed(graphOptions.Edge, offset),
                    Declared = true,
                };
            }
            if (TypeText.WithoutOptional((text ?? string.Empty).Trim()) == KType.Graph)
            {
                return new TypeShape(KType.Graph) { Declared = true };
            }
            string t = TypeText.WithoutOptional(WithoutTypeArguments((text ?? string.Empty).Trim()));
            // fn first<T>(items: T[]): T: inside the function, T is whatever a call gives it.
            if (IsTypeParameter(ItemBase(t), offset)) return TypeShape.ExplicitAny;
            int depth = 0;
            while (TypeText.ItemOf(t) is string item)
            {
                depth++;
                t = item;
            }
            TypeShape shape = t.ToLowerInvariant() switch
            {
                "int" or "float" => new TypeShape(KType.Number) { Declared = depth == 0, Spelling = t.ToLowerInvariant() },
                "number" => new TypeShape(KType.Number) { Declared = depth == 0 },
                "string" => new TypeShape(KType.String) { Declared = depth == 0 },
                KType.Markdown or KType.Latex or KType.FormattedFile or KType.Document => new TypeShape(t.ToLowerInvariant()) { Declared = depth == 0 },
                "bool" => new TypeShape(KType.Bool) { Declared = depth == 0 },
                "list" => new TypeShape(KType.List),
                "set" when t == KType.Set => new TypeShape(KType.Set) { Declared = depth == 0 },
                "map" => new TypeShape(KType.Map),
                "fn" => new TypeShape(KType.Fn),
                "date" => new TypeShape(KType.Date),
                "email" => new TypeShape(KType.Email) { Declared = depth == 0 },
                "password" => new TypeShape(KType.Password) { Declared = depth == 0 },
                "handle" => new TypeShape(KType.Handle) { Declared = depth == 0 },
                "uuid" => new TypeShape(KType.Uuid) { Declared = depth == 0 },
                "regex" => new TypeShape(KType.Regex) { Declared = depth == 0 },
                "any" => TypeShape.ExplicitAny,
                _ => null,
            };
            if (shape == null && NativeTypes.Get(t) is NativeTypeInfo native)
            {
                // port is a number; the other native types are text with a meaning of their own.
                shape = new TypeShape(native.Name == "port" ? KType.Number : native.Name) { Declared = depth == 0 };
            }
            if (shape == null && t.Length > 0)
            {
                Symbol symbol = result.RootScope.Innermost(offset).Lookup(t, offset);
                shape = symbol?.EnumValues != null ? EnumMember(symbol, depth == 0)
                    : symbol?.Shape.Type == KType.Type ? symbol.Shape.Instance
                    // An <enum> declared further down, or before its scope is walked, is still a string.
                    : result.Markup.DescendantElements().FirstOrDefault(e => e.Name == "enum" && e.GetAttributeValue("name")?.Trim() == t) is KScript.Syntax.Markup.MarkupElement declaredEnum
                        ? new TypeShape(KType.String) { ValueChoices = EnumWordsOf(declaredEnum) }
                    : null;
            }
            if (shape == null && t == KScript.Syntax.Markup.MaskContract.Contract)
            {
                // Any type that extends Mask: a layout and what each of its characters matches.
                shape = new TypeShape(KType.Map) { Name = t, Declared = depth == 0 };
                shape.Fields[KScript.Syntax.Markup.MaskContract.Layout] = new FieldInfo(KScript.Syntax.Markup.MaskContract.Layout, new TypeShape(KType.String), default, "The mask's picture, one character a cell.");
                shape.Fields[KScript.Syntax.Markup.MaskContract.Symbols] = new FieldInfo(KScript.Syntax.Markup.MaskContract.Symbols, new TypeShape(KType.Map), default, "What each character of the layout matches.");
            }
            for (int i = 0; i < depth && shape != null; i++)
            {
                shape = new TypeShape(KType.List) { Element = shape };
            }
            return shape;
        }

        /// <summary>The words an &lt;enum&gt; element lists, or null when it lists none.</summary>
        private static IReadOnlyList<string> EnumWordsOf(KScript.Syntax.Markup.MarkupElement e)
        {
            List<string> words = EnumValues.Read(e.GetAttributeValue("values"));
            return words.Count > 0 ? words : null;
        }

        /// <summary>A value of an enum: text that is one of its members, shown as the enum's name (<c>Status</c>).</summary>
        internal static TypeShape EnumMember(Symbol enumSymbol, bool declared = true) =>
            new TypeShape(KType.String) { Declared = declared, Spelling = enumSymbol.Name, Enum = enumSymbol, ValueChoices = enumSymbol.EnumValues };

        /// <summary>The type without the arguments given where it is used: <c>uuid(v: 4)</c> is uuid, <c>string[](max: 5)</c> is string[].</summary>
        internal static string WithoutTypeArguments(string text)
        {
            int open = text.IndexOf('(');
            if (open <= 0)
            {
                return text;
            }
            // Post.fields(except: [body]) keeps its arguments: they choose the names.
            if (KScript.Runtime.TypeRef.Parse(text) is KScript.Runtime.TypeRef { IsDerived: true }) return text;
            if (KScript.Runtime.TypeRef.Parse(text) is KScript.Runtime.TypeRef type)
            {
                int listDepth = type.ListDepth;
                for (var inner = type.ArgBase; inner != null; inner = inner.ArgBase)
                {
                    listDepth += inner.ListDepth;
                }
                return type.Name + string.Concat(Enumerable.Repeat("[]", listDepth)) + (type.Optional ? "?" : string.Empty);
            }
            // Retain the name while an incomplete type argument is being edited.
            return text.Substring(0, open).Trim();
        }

        /// <summary>The user function (declared or imported) a call names, or null for a built-in command.</summary>
        private Symbol FunctionNamed(string name, int offset)
        {
            Symbol s = result.ScopeAt(offset).Lookup(name, offset, includeMethods: true);
            if (s == null && name.IndexOf('.') is int dot and > 0
                && result.ScopeAt(offset).Lookup(name.Substring(0, dot), offset) is { Kind: SymbolKind.Import } import)
            {
                // @notes.find(...): a function of a script imported with an alias returns what it returns there.
                import.Members.TryGetValue(name.Substring(dot + 1), out s);
            }
            return s?.Kind == SymbolKind.Function ? s : null;
        }

        /// <summary>
        /// The type whose methods a value uses for <paramref name="name"/>: a model's or record's own (KScript.Data's
        /// <c>User->where()</c>, <c>$user->save()</c>) when it has that method, otherwise its plain type's.
        /// </summary>
        internal string ReceiverType(string name, TypeShape receiver) =>
            receiver.Kind != null && catalog.GetMethods(name, receiver.Kind).Any(m => m.ReceiverType == receiver.Kind) ? receiver.Kind
            : TypedListReceiver(receiver) is string list && catalog.GetMethods(name, list).Any(m => m.ReceiverType == list) ? list
            : receiver.Type;

        /// <summary>
        /// "semver[]" for a list whose items are all one native type, whose methods (->latest()) it has on top of a
        /// list's; null for any other value.
        /// </summary>
        internal static string TypedListReceiver(TypeShape receiver) =>
            receiver?.Type == KType.List && NativeTypes.IsNative(receiver.Element?.Type) ? receiver.Element.Type + "[]" : null;

        /// <summary>
        /// What a KScript.Data method that doesn't say Self gives: a query on User is a query of Users, and a record
        /// method's record is the record. Methods typed with Self (->find(): Self?) are read by <see cref="DataColumns.Returns"/>.
        /// </summary>
        private static TypeShape ModelResult(CallableInfo method, TypeShape receiver)
        {
            TypeShape record = DataColumns.SelfOf(receiver);
            if (record == null || method.Role != CallableRole.Records)
            {
                return null;
            }
            switch (method.ReturnType)
            {
                case KType.Query:
                    return new TypeShape(KType.Query) { Name = record.Name, Instance = record };
                case KType.SearchQuery:
                    // Book->search('dune') is a search of Books: its ->get() gives Books.
                    return new TypeShape(KType.SearchQuery) { Name = record.Name, Instance = record };
                case KType.Record:
                    return record;
                default:
                    return null;
            }
        }

        /// <summary>What a method returns when called on a value of this shape.</summary>
        public static TypeShape MethodResult(CallableInfo method, TypeShape receiver, IReadOnlyList<ArgumentNode> args = null)
        {
            if (DataColumns.Returns(method, receiver, args) is TypeShape self)
            {
                return self;
            }
            if (receiver.Type == KType.Sequence)
            {
                // A pick is still a list even when the outer sequence produces one pick at a time.
                if (method.Name is "combinations" or "permutations")
                    return new TypeShape(KType.Sequence) { Element = ItemsOf(receiver), Picks = args == null ? -1 : PickSize(args) };
                if (method.Name is "to_list" or "eager") return new TypeShape(KType.List) { Element = receiver.Element, Picks = receiver.Picks };
                if (method.Name is "first" or "find") return receiver.Element ?? TypeShape.Unknown;
                if (method.ReturnType == KType.Sequence && method.Name != "map") return receiver;
            }
            if (receiver.Type == KType.List)
            {
                if (method.Name == "lazy") return new TypeShape(KType.Sequence) { Element = receiver.Element, Picks = receiver.Picks };
                if (SameShapeListMethods.Contains(method.Name))
                {
                    return receiver.RefinementBase ?? receiver;
                }
                if (ListOfListMethods.Contains(method.Name))
                {
                    return new TypeShape(KType.List) { Element = receiver.RefinementBase ?? receiver };
                }
                if (ItemListMethods.Contains(method.Name))
                {
                    return receiver.Element ?? TypeShape.Unknown;
                }
            }
            return ShapeOfTypeName(method.ReturnType);
        }

        private static TypeShape PluckedShape(TypeShape item, ExprNode selector)
        {
            static string Key(ExprNode node) => node switch
            {
                IdentifierNode id => id.Name,
                LiteralNode { Kind: LiteralKind.String } text => text.Value,
                MemberNode member => member.DottedName,
                _ => null,
            };

            FieldInfo Field(string key) => item != null && item.Fields.TryGetValue(key, out var field)
                ? field : new FieldInfo(key, TypeShape.Unknown, null);
            if (selector is ListNode keys)
            {
                var projected = new TypeShape(KType.Map);
                foreach (var expression in keys.Items)
                    if (Key(expression) is string key) projected.Fields.TryAdd(key, Field(key));
                return new TypeShape(KType.List) { Element = projected };
            }
            return new TypeShape(KType.List) { Element = Key(selector) is string single ? Field(single).Shape : TypeShape.Unknown };
        }

        /// <summary>A model's scope called on the model or one of its queries: <c>User->admins()</c>, <c>$q->admins()</c>.</summary>
        internal static Symbol ScopeOf(TypeShape receiver, string name) =>
            (receiver.Kind == KType.Model || receiver.Type == KType.Query) && receiver.Instance != null && receiver.Instance.Scopes.TryGetValue(name, out Symbol scope) ? scope : null;

        /// <summary>How many items each pick of ->combinations(size) holds: the size when it is written as a number, else -1.</summary>
        private static int PickSize(IReadOnlyList<ArgumentNode> args) =>
            args.FirstOrDefault(a => a.Name is null or "size")?.Value is LiteralNode { Kind: LiteralKind.Number } size && int.TryParse(size.Value, out int n) ? n : -1;

        /// <summary>
        /// ->shapes() gives matches { kind, points }. From text, a list of values, a grid or a 3D list each point is a
        /// cell { row, column, value }, with symbol when a mask is looked for, and layer in 3D (a 3D list, or a mask with layers).
        /// </summary>
        private TypeShape ShapesResult(TypeShape receiver, IReadOnlyList<ArgumentNode> args, ExpressionRegion region)
        {
            args ??= Array.Empty<ArgumentNode>();
            ExprNode maskArgument = args.FirstOrDefault(a => a.Name == "mask")?.Value
                ?? (args.Count > 0 && args[0].Name == null && args[0].Value is not IdentifierNode { Name: "square" or "rectangle" or "line" or "circle" or "rotated" } ? args[0].Value : null);
            List<MaskDeclaration> masks = MasksNamed(maskArgument, region);
            TypeShape spot = ShapePoint(receiver, maskArgument, masks);
            var match = new TypeShape(KType.Map);
            // Its kinds, once every mask is known: each mask's name and each built-in shape written.
            bool masksKnown = maskArgument == null || (maskArgument is ListNode all ? all.Items.Count : maskArgument is IdentifierNode ? 1 : -1) == masks.Count;
            List<string> kinds = masks.Select(m => m.Type.GetAttributeValue("name")?.Trim())
                .Concat(args.Where(a => a.Name == null).Select(a => a.Value).OfType<IdentifierNode>().Select(i => i.Name).Where(n => n is "square" or "rectangle" or "line" or "circle"))
                .Where(n => n != null).Distinct().ToList();
            match.Fields["kind"] = new FieldInfo("kind", new TypeShape(KType.String) { ValueChoices = masksKnown && kinds.Count > 0 ? kinds : null }, null, "Which shape it is: square, rectangle, line or circle, or the mask's type name.");
            match.Fields["points"] = new FieldInfo("points", new TypeShape(KType.List) { Element = spot ?? TypeShape.Unknown }, null, "Its points in reading order.");
            return new TypeShape(KType.List) { Element = match };
        }

        private TypeShape ShapePoint(TypeShape receiver, ExprNode maskArgument, List<MaskDeclaration> masks)
        {
            TypeShape cell = receiver.Type == KType.String ? new TypeShape(KType.String) : receiver.Element;
            int depth = 1;
            while (cell?.Type == KType.List && depth < 3)
            {
                cell = cell.Element;
                depth++;
            }
            TypeShape spot;
            if (receiver.Type == KType.List && depth == 1 && maskArgument == null)
            {
                // A list of points: each match gives the points back.
                spot = receiver.Element;
            }
            else
            {
                // Its fields are all it has once the input's depth and every mask are known: .layer on a flat match is a mistake.
                int named = maskArgument is ListNode items ? items.Items.Count : maskArgument is IdentifierNode ? 1 : -1;
                bool known = (receiver.Type == KType.String || cell != null && cell.Type != KType.Any) && (maskArgument == null || named == masks.Count);
                spot = new TypeShape(KType.Map) { Name = known ? "A point of a match" : null, Closed = known };
                if (depth == 3 || masks.Any(m => m.Layers > 1)) spot.Fields["layer"] = new FieldInfo("layer", new TypeShape(KType.Number), null, "Which layer the cell is in, from 0 at the top.");
                spot.Fields["row"] = new FieldInfo("row", new TypeShape(KType.Number), null);
                spot.Fields["column"] = new FieldInfo("column", new TypeShape(KType.Number), null);
                spot.Fields["value"] = new FieldInfo("value", cell ?? TypeShape.Unknown, null);
                if (maskArgument != null) spot.Fields["symbol"] = new FieldInfo("symbol", new TypeShape(KType.String), null, "The character of the mask's layout drawn over this cell.");
            }
            return spot;
        }

        /// <summary>The masks a ->shapes() argument names (Tree, or [Block, Ell]) that are declared where the editor can read them.</summary>
        internal List<MaskDeclaration> MasksNamed(ExprNode value, ExpressionRegion region)
        {
            var masks = new List<MaskDeclaration>();
            if (value == null) return masks;
            foreach (IdentifierNode id in (value is ListNode list ? list.Items.AsEnumerable() : new[] { value }).OfType<IdentifierNode>())
            {
                int at = region.Source.ToSource(id.Span.Start);
                if (MaskDeclaration.Read(result.TypeElement(result.RootScope.Innermost(at).Lookup(id.Name, at))) is MaskDeclaration mask)
                    masks.Add(mask);
            }
            return masks;
        }

        /// <summary>
        /// What a type's <c>value:</c> rule gives, worked out before the walk so every use of the type, wherever it is
        /// written, knows what its values read as. <c>$value</c> (or a <c>fn(text) =></c> callback's parameter) is the
        /// checked value, <paramref name="text"/>, and <c>.group(1)</c> or <c>$this</c> is the value as its type,
        /// <paramref name="self"/>. A chain of method calls on those is followed; anything else is inferred as usual.
        /// </summary>
        internal TypeShape ComputedResult(ExprNode node, TypeShape text, TypeShape self, ExpressionRegion region, string parameter = null)
        {
            switch (node)
            {
                case VariableNode { Name: "value" } when parameter == null:
                    return text;
                case VariableNode v when v.Name == parameter:
                    return text;
                case VariableNode { Name: "this" or ExpressionParser.ItemParameter }:
                    return self;
                case LambdaNode { DotName: not null } dot:
                    return ComputedResult(ExpressionParser.DotMethodCalls(dot.Body), text, self, region, parameter);
                case LambdaNode { Parameters.Count: 1 } callback when parameter == null && callback.Body is not FunctionBlockNode:
                    return ComputedResult(callback.Body, text, self, region, callback.Parameters[0].Name);
                case MethodCallNode m:
                    return InferMethod(m.Name, ComputedResult(m.Target, text, self, region, parameter), m.Arguments, region);
                case PipeNode { Right: CallNode { Callee: IdentifierNode id } call } pipe when FunctionNamed(id.Name, region.Source.ToSource(id.Span.Start)) == null:
                    return InferMethod(id.Name, ComputedResult(pipe.Left, text, self, region, parameter), call.Arguments, region);
                default:
                    return Infer(node, region);
            }
        }

        private TypeShape InferMethod(string name, TypeShape receiver, IReadOnlyList<ArgumentNode> args, ExpressionRegion region)
        {
            if (result.DeclaredMethod(receiver, name) is Symbol own)
            {
                return own.ReturnShape;
            }
            if (name == "shapes" && (receiver.Type == KType.List || receiver.Type == KType.String)) return ShapesResult(receiver, args, region);
            if (name == "reduce" && receiver.Type is KType.List or KType.Map or KType.Set && ReducedShape(receiver, args, region) is TypeShape reduced)
            {
                return reduced;
            }
            if (receiver.Type == KType.List)
            {
                if (InferListOperation(name, receiver, args, region) is TypeShape listResultShape) return listResultShape;
            }

            if (InferContainerOperation(name, receiver) is TypeShape containerResult) return containerResult;
            return InferCatalogMethod(name, receiver, args, region);
        }

        private TypeShape InferListProjection(string name, TypeShape receiver, IReadOnlyList<ArgumentNode> args, ExpressionRegion region)
        {
            if (name == "pluck" && args.Count == 1) return PluckedShape(receiver.Element, args[0].Value);
            if (name == "only" && args.Count == 1)
            {
                string elementType = args[0].Value switch
                {
                    IdentifierNode id => id.Name,
                    LiteralNode { Kind: LiteralKind.String } text => text.Value,
                    _ => null,
                };
                if (KScript.Runtime.ListFilters.IsTypeName(elementType))
                {
                    TypeShape element = TypeNamed(elementType, region.Source.ToSource(args[0].Value.Span.Start)) ?? new TypeShape(elementType);
                    return new TypeShape(KType.List) { Element = receiver.Element?.Type == element.Type ? receiver.Element : element };
                }
            }
            // ->cells() on a list of lists: every row or column has the rows' shape, one row or column is a row, and
            // a row and a column together are one cell. $grid->cells(row: 0, column: 2) is a string.
            if (name == "cells")
            {
                bool row = args.Any(a => a.Name == "row"), column = args.Any(a => a.Name == "column");
                TypeShape grid = receiver.RefinementBase ?? receiver;
                if (row && column) return grid.Element?.Element ?? TypeShape.Unknown;
                if (row || column) return grid.Element ?? new TypeShape(KType.List);
                return grid;
            }
            return null;
        }

        private TypeShape InferListOperation(string name, TypeShape receiver, IReadOnlyList<ArgumentNode> args, ExpressionRegion region)
        {
            if (InferListProjection(name, receiver, args, region) is TypeShape projection) return projection;
            if (SameShapeListMethods.Contains(name))
            {
                return receiver.RefinementBase ?? receiver;
            }
            if (ListOfListMethods.Contains(name))
            {
                return new TypeShape(KType.List) { Element = receiver.RefinementBase ?? receiver, Picks = name is "combinations" or "permutations" ? PickSize(args) : 0 };
            }
            // ->group_by(fn) is a map from fn's result to lists of the items: its values are lists like the receiver.
            if (name == "group_by")
            {
                return new TypeShape(KType.Map) { Element = ItemsOf(receiver) };
            }
            // ->to_map(fn) keys each item by fn's result: its values are the items.
            if (name == "to_map")
            {
                return receiver.Element == null ? new TypeShape(KType.Map) : new TypeShape(KType.Map) { Element = receiver.Element };
            }
            // ->partition(fn) is [matching, remaining]: two lists like the receiver.
            if (name == "partition")
            {
                return new TypeShape(KType.List) { Element = ItemsOf(receiver) };
            }
            // $grid->positions_of('#') is a list of points: { row, column }.
            if (name == "positions_of")
            {
                var point = new TypeShape(KType.Map);
                point.Fields["row"] = new FieldInfo("row", new TypeShape(KType.Number), null);
                point.Fields["column"] = new FieldInfo("column", new TypeShape(KType.Number), null);
                return new TypeShape(KType.List) { Element = point };
            }
            if (ItemListMethods.Contains(name))
            {
                return receiver.Element ?? TypeShape.Unknown;
            }
            return null;
        }

        private TypeShape InferGraphMethod(string name, TypeShape receiver)
        {
            if (receiver.Type == KType.Graph && catalog.GetMethods(name, KType.Graph, receiver.Facts).FirstOrDefault(m => m.ReceiverType == KType.Graph) is CallableInfo graphMethod)
            {
                // A graph's methods keep its nodes' shape: ->add() and ->only() give the same kind of graph, and
                // ->nodes() and ->neighbours() lists of its nodes.
                if (graphMethod.ReturnType == KType.Graph) return receiver;
                if (name is "nodes" or "neighbours" or "order" or "walk") return new TypeShape(KType.List) { Element = receiver.Element };
                // A route's .nodes are the graph's nodes and its .edges its edges; ->groups() lists groups of nodes.
                if (name == "path") return GraphPathShape(receiver);
                if (name is "paths" or "cycles") return new TypeShape(KType.List) { Element = GraphPathShape(receiver) };
                if (name == "edges") return new TypeShape(KType.List) { Element = GraphEdgeShape(receiver) };
                if (name == "groups") return new TypeShape(KType.List) { Element = new TypeShape(KType.List) { Element = receiver.Element } };
            }
            return null;
        }

        private TypeShape InferContainerOperation(string name, TypeShape receiver)
        {
            // A map whose values are all of one kind (->group_by()'s lists): ->values() lists them, ->get() gives one,
            // and the methods that keep a map's values (->filter(), ->sort(), ->set()) keep its kind.
            // A map's keys are text, whatever its values are.
            if (receiver.Type == KType.Map && name == "keys") return new TypeShape(KType.List) { Element = new TypeShape(KType.String) };
            if (receiver.Type == KType.Map && receiver.Fields.Count == 0 && receiver.Element is TypeShape mapValue)
            {
                if (name == "values") return new TypeShape(KType.List) { Element = mapValue };
                if (name == "get") return mapValue;
                if (SameShapeMapMethods.Contains(name)) return receiver;
            }
            if (InferGraphMethod(name, receiver) is TypeShape graphResult) return graphResult;
            if (receiver.Type == KType.Set && catalog.GetMethods(name, KType.Set, receiver.Facts).FirstOrDefault(m => m.ReceiverType == KType.Set) is CallableInfo setMethod)
            {
                // A set's methods keep its items' shape: ->filter() and ->add() give the same kind of set, ->sort() a
                // list of its items and ->find() one of them. ->map() makes new items, so only their set is known.
                if (setMethod.ReturnType == KType.Set) return name == "map" ? new TypeShape(KType.Set) : receiver;
                if (setMethod.ReturnType == KType.List) return new TypeShape(KType.List) { Element = receiver.Element };
                if (setMethod.ReturnType == KType.Any && name is "find" or "max" or "min") return receiver.Element ?? TypeShape.Unknown;
            }
            return null;
        }

        private TypeShape InferCatalogMethod(string name, TypeShape receiver, IReadOnlyList<ArgumentNode> args, ExpressionRegion region)
        {
            string type = ReceiverType(name, receiver);
            List<CallableInfo> methods = catalog.GetMethods(name, type, receiver.Facts).Where(m => KType.AcceptsMethod(m.ReceiverType, m.Name, type, receiver.Facts)).ToList();
            if (receiver == TypeShape.ExplicitAny)
            {
                methods.RemoveAll(m => m.ReceiverType != KType.Any);
                if (methods.Count == 0) return TypeShape.ExplicitAny;
            }
            // A value of no known type whose method several types have, giving different things (a url's ->with() and a
            // query's): its result isn't known either, rather than the first type's.
            if ((type == null || type == KType.Any) && methods.All(m => m.ReceiverType != KType.Any)
                && methods.Select(m => m.ReturnType).Distinct(StringComparer.Ordinal).Skip(1).Any())
            {
                return TypeShape.Unknown;
            }
            CallableInfo method = methods.FirstOrDefault(m => args.Count >= m.MinArgs && args.Count <= m.MaxArgs) ?? methods.FirstOrDefault();
            // A csv's ->cells() is a list of rows or cells, unless row: picks one row (or one cell).
            bool csvCells = method is { Name: "cells", ReceiverType: KType.Csv };
            // ->cells(columns) is a map of columns under a header, and a list without one, so it isn't known here.
            if (csvCells && args.Any(a => a.Name == null && a.Value is IdentifierNode { Name: "columns" }))
            {
                return TypeShape.Unknown;
            }
            bool listResult = method?.ReturnType == KType.List || (csvCells && !args.Any(a => a.Name == "row"));
            // ->cells(as: Price) gives a list, so each item is a Price.
            if (args.Count > 0 && MappedShape(method, args, 0, listResult ? new TypeShape(KType.List) : null, region) is TypeShape mapped)
            {
                return mapped;
            }
            if (csvCells && listResult)
            {
                // A ```csv block's rows have its header's columns.
                return new TypeShape(KType.List) { Element = receiver.Element };
            }
            if (method != null && ModelResult(method, receiver) is TypeShape records)
            {
                return records;
            }
            return method != null ? MethodResult(method, receiver, args) : TypeShape.Unknown;
        }


        /// <summary>A type without its [] parts: Repo for Repo[][].</summary>
        internal static string ItemBase(string type)
        {
            string t = type ?? string.Empty;
            while (TypeText.ItemOf(t) is string item) t = item;
            return t.Trim();
        }

        /// <summary>The type parameters of a function element: T and U for <c>fn pair&lt;T, U&gt;</c>.</summary>
        internal static IReadOnlyList<string> TypeParametersOf(KScript.Syntax.Markup.MarkupElement fn) =>
            fn?.GetAttributeValue("generics") is string written
                ? written.Split(',').Select(n => n.Trim()).Where(n => n.Length > 0).ToList()
                : Array.Empty<string>();

        /// <summary>True when <paramref name="name"/> is a type parameter of a function the offset is in (its header or its body).</summary>
        internal bool IsTypeParameter(string name, int offset)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 0 && !char.IsUpper(name[0]) || result.Markup == null) return false;
            return result.Markup.DescendantElements().Any(e => e.Name == "fn" && e.Span.Start <= offset && offset <= e.Span.End
                && TypeParametersOf(e).Contains(name, StringComparer.Ordinal));
        }

        /// <summary>
        /// What a call of a function with type parameters returns, with them filled in from its arguments: @first([1, 2])
        /// of <c>fn first&lt;T&gt;(items: T[]): T</c> is a number. Null when the return type names none, or a call doesn't say.
        /// </summary>
        internal TypeShape GenericReturn(Symbol fn, CommandCallNode call, ExpressionRegion region)
        {
            IReadOnlyList<string> names = TypeParametersOf(fn.DeclaringElement);
            string returns = fn.DeclaringElement?.GetAttributeValue("returns")?.Trim();
            if (names.Count == 0 || returns == null) return null;
            string bare = TypeText.WithoutOptional(returns).Trim();
            int depth = 0;
            while (TypeText.ItemOf(bare) is string item)
            {
                depth++;
                bare = item.Trim();
            }
            if (!names.Contains(bare, StringComparer.Ordinal) || BindTypeParameters(fn, call, region).TryGetValue(bare, out var bound) is false) return null;
            TypeShape shape = bound.Shape;
            for (int i = 0; i < depth; i++) shape = new TypeShape(KType.List) { Element = shape };
            return shape;
        }

        /// <summary>For each type parameter a call's arguments fill in, the first argument's shape and that argument.</summary>
        internal Dictionary<string, (TypeShape Shape, ArgumentNode From)> BindTypeParameters(Symbol fn, CommandCallNode call, ExpressionRegion region)
        {
            var bound = new Dictionary<string, (TypeShape, ArgumentNode)>(StringComparer.Ordinal);
            IReadOnlyList<string> names = TypeParametersOf(fn.DeclaringElement);
            if (names.Count == 0) return bound;
            foreach ((FunctionParameter parameter, ArgumentNode argument) in ArgumentsOf(fn, call))
            {
                if (parameter.Type == null || argument.Value == null) continue;
                string type = TypeText.WithoutOptional(parameter.Type).Trim();
                bool list = TypeText.ItemOf(type) is string item && names.Contains(item.Trim(), StringComparer.Ordinal);
                string name = list ? TypeText.ItemOf(type).Trim() : type;
                if (!names.Contains(name, StringComparer.Ordinal) || bound.ContainsKey(name)) continue;
                TypeShape given = Infer(argument.Value, region);
                TypeShape shape = list ? given.Type == KType.List ? given.Element : null : given;
                if (shape == null || shape.IsVague) continue;
                bound[name] = (shape, argument);
            }
            return bound;
        }

        /// <summary>The call's arguments with the parameters they fill: in their places, then by name.</summary>
        internal static IEnumerable<(FunctionParameter Parameter, ArgumentNode Argument)> ArgumentsOf(Symbol fn, CommandCallNode call)
        {
            int place = 0;
            foreach (ArgumentNode argument in call.Arguments)
            {
                FunctionParameter parameter = argument.Name != null
                    ? fn.Parameters.FirstOrDefault(p => p.Name == argument.Name)
                    : place < fn.Parameters.Count ? fn.Parameters[place++] : null;
                if (parameter != null) yield return (parameter, argument);
            }
        }

        /// <summary>
        /// One edge of <paramref name="graph"/>: <c>.from</c> and <c>.to</c> are its nodes, <c>.value</c> what it carries,
        /// and a record it carries (<c>graph(edge: Road)</c>) lends the edge its fields, as the run reads <c>$edge.minutes</c>.
        /// </summary>
        internal static TypeShape GraphEdgeShape(TypeShape graph)
        {
            TypeShape node = graph?.Element is { Type: not KType.Any } known ? known : new TypeShape(KType.Any);
            TypeShape carried = graph?.Edge is { Type: not KType.Any } value ? value : new TypeShape(KType.Any);
            var edge = new TypeShape(KType.GraphEdge) { Edge = graph?.Edge };
            edge.Fields["from"] = new FieldInfo("from", node, null, "The node the edge leaves from (in a two-way graph, the end it was read from).");
            edge.Fields["to"] = new FieldInfo("to", node, null, "The node the edge leads to.");
            edge.Fields["value"] = new FieldInfo("value", carried, null, "What the edge carries.");
            edge.Fields["weight"] = new FieldInfo("weight", new TypeShape(KType.Number), null, "The edge's number, when it carries a plain number.");
            foreach (KeyValuePair<string, FieldInfo> field in carried.Fields) edge.Fields.TryAdd(field.Key, field.Value);
            return edge;
        }

        /// <summary>A route through <paramref name="graph"/>: its nodes, its edges, what it costs and how many steps it takes.</summary>
        internal static TypeShape GraphPathShape(TypeShape graph)
        {
            var path = new TypeShape(KType.GraphPath);
            path.Fields["nodes"] = new FieldInfo("nodes", new TypeShape(KType.List) { Element = graph?.Element }, null, "The nodes the route passes through, first to last.");
            path.Fields["edges"] = new FieldInfo("edges", new TypeShape(KType.List) { Element = GraphEdgeShape(graph) }, null, "The edges the route takes, in order.");
            path.Fields["cost"] = new FieldInfo("cost", new TypeShape(KType.Number), null, "What the route costs: its edges' costs added up, or its steps when nothing else is counted.");
            path.Fields["steps"] = new FieldInfo("steps", new TypeShape(KType.Number), null, "How many edges the route takes.");
            return path;
        }

        /// <summary>
        /// One row of a ```csv block with a header: a field per column, a number where every cell of the column is
        /// written as one (as ->cells() reads them) and text otherwise. Null without a header or when it doesn't read.
        /// </summary>
        internal static TypeShape CsvRow(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || !KScript.Runtime.Csv.HasHeader(text)) return null;
            List<(long Line, string[] Fields)> lines;
            try { lines = KScript.Runtime.Csv.Lines(null, text); }
            catch (KScript.Runtime.KScriptException) { return null; }
            if (lines.Count == 0) return null;
            var row = new TypeShape(KType.Map);
            string[] header = lines[0].Fields;
            for (int column = 0; column < header.Length; column++)
            {
                string name = header[column].Trim();
                if (name.Length == 0 || row.Fields.ContainsKey(name)) continue;
                bool numbers = lines.Count > 1 && lines.Skip(1).All(l => column >= l.Fields.Length || KScript.Runtime.Csv.IsNumber(l.Fields[column].Trim()));
                row.Fields[name] = new FieldInfo(name, new TypeShape(numbers ? KType.Number : KType.String), null, $"The {name} column of each row.");
            }
            return row.Fields.Count > 0 ? row : null;
        }
    }
}
