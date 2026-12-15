using System.Runtime.CompilerServices;
using PdfSharp.Pdf;
using ResourceKind = Hisui.Pdf.Core.Services.PageContentWalker.ResourceKind;

namespace Hisui.Pdf.Core.Services;

internal static partial class PageImport
{
    /// <summary>Most content bytes decoded for one kept page (every stream it draws through; each stream is decoded once
    /// for all pages).</summary>
    private const long MaxResourceBytesPerPage = 64L << 20;

    /// <summary>Most units of work (a stream queued, a name looked up) spent on one kept page.</summary>
    private const long MaxResourceWorkPerPage = 2_000_000;

    /// <summary>Deepest chain of content followed (a form in a form, a glyph in a pattern …): PDFium draws no deeper than
    /// about 40 levels.</summary>
    private const int MaxResourceDepth = 64;

    /// <summary>Most entries looked at in one colour space value for the names it may look up.</summary>
    private const int MaxColorSpaceScan = 1_000;

    /// <summary>Deepest chain of colour spaces named by colour spaces followed (the walk recurses there).</summary>
    private const int MaxColorSpaceNesting = 8;

    private static readonly string[] DefaultColorSpaces = ["/DefaultGray", "/DefaultRGB", "/DefaultCMYK"];

    private static string KeyOf(ResourceKind kind) => kind switch
    {
        ResourceKind.Font => "/Font",
        ResourceKind.XObject => "/XObject",
        ResourceKind.ExtGState => "/ExtGState",
        ResourceKind.ColorSpace => "/ColorSpace",
        ResourceKind.Pattern => "/Pattern",
        ResourceKind.Shading => "/Shading",
        _ => "/Properties",
    };

    private static ResourceKind? KindOf(string key) => key switch
    {
        "/Font" => ResourceKind.Font,
        "/XObject" => ResourceKind.XObject,
        "/ExtGState" => ResourceKind.ExtGState,
        "/ColorSpace" => ResourceKind.ColorSpace,
        "/Pattern" => ResourceKind.Pattern,
        "/Shading" => ResourceKind.Shading,
        "/Properties" => ResourceKind.Properties,
        _ => null,
    };

    /// <summary>A resource dictionary (null: none) and the object whose /Resources it is (a page, form, appearance,
    /// Type 3 font or glyph, tiling pattern, soft-mask group): what a pruned copy replaces.</summary>
    private readonly record struct Scope(PdfDictionary Holder, PdfDictionary? Resources);

    /// <summary>
    /// Content to read for the names it looks up: <paramref name="Streams"/> (a page's /Contents are one), where a name
    /// is looked up (<paramref name="Scopes"/>: the content's own resources first, then where a name it lacks is looked
    /// for next), and whether the lookup is known (false) or over-approximated (<paramref name="MarkAll"/>: the name is
    /// kept wherever it is looked up to the same object). Every viewer consults the first <paramref name="Definite"/>
    /// scopes, in order (a pattern's, glyph's or soft mask's own resources, a Type 3 font's; all of them for content
    /// whose lookup is known); the others are fallbacks that differ between viewers.
    /// </summary>
    private sealed record Item(IReadOnlyList<PdfDictionary> Streams, Scope[] Scopes, bool MarkAll, int Depth, int Definite);

    /// <summary>
    /// What each kept page draws, by resource name, at every level, as PDFium looks names up
    /// (CPDF_StreamContentParser::FindResourceObj, CPDF_Form's ChooseResourcesDict): content looks a name up in its own
    /// resources (a form without /Resources in those of the content drawing it), and where they lack that kind of
    /// resource, in the page's. A page's content and its annotations' appearances are read, then every form drawn, every
    /// Type 3 font's glyphs, every tiling pattern and soft-mask group, and the colour space names images, shadings,
    /// groups and colour spaces name. Glyphs, patterns and soft-mask groups are over-approximated: their names are kept in
    /// their own resources, their font's, and every scope of the content that uses them, except where their own
    /// resources (or the Type 3 font's) hold the name: every viewer takes it from there (ISO 32000-1 8.7.3.3, 9.6.5), so
    /// it is kept there only. A later scope that holds another object by that name (one a page left out may draw), or
    /// holds it where the scope found lacks it, is not pruned but frozen, so the leak check sees what it holds
    /// (redaction then rebuilds the page from its render).
    /// <para>
    /// Content that can't be read as PDFium reads it (a filter, a damaged stream, an inline image whose end PDFium finds
    /// otherwise, a name with a malformed escape, a resource named by a string), past <see cref="MaxResourceDepth"/>, or
    /// past the page's budgets, makes every scope it may look names up in "frozen": that resource dictionary is not
    /// pruned. <see cref="Prune"/> gives every other holder a copy of its resources with only the names drawn (the
    /// objects in it shared), when that drops anything.
    /// </para>
    /// </summary>
    private sealed class ResourceUse(CancellationToken ct, Dictionary<PdfDictionary, List<(ResourceKind, string)>?> names)
    {
        private readonly Dictionary<PdfDictionary, PdfDictionary?> _resources = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PdfDictionary, Dictionary<ResourceKind, HashSet<string>>> _used = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<PdfDictionary> _frozen = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PdfDictionary, List<(ResourceKind, string)>?> _names = names;

        /// <summary>Units of work spent walking and pruning.</summary>
        public long Work { get; private set; }

        /// <summary>Each holder whose /Resources <see cref="Prune"/> replaced, with what it had before (null: none).</summary>
        public Dictionary<PdfDictionary, PdfItem?> Replaced { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>The holder's resources were walked and pruned to (or found to hold only) what is drawn.</summary>
        public bool IsDetermined(PdfDictionary holder) => _resources.ContainsKey(holder) && !_frozen.Contains(holder);

        public void WalkPage(PdfPage page)
        {
            var pageScope = new Scope(page, EffectiveResources(page));
            _resources.TryAdd(page, pageScope.Resources);
            var pending = new Queue<Item>();
            var queued = new HashSet<ItemKey>();
            var decoder = new PdfObjectEditService.ContentDecoder(MaxResourceBytesPerPage, MaxResourceBytesPerPage, ct);
            long work = 0;
            var colorSpaceNesting = 0;

            if (ContentStreams(page) is { } contents) Enqueue(new Item(contents, [pageScope], false, 0, 1));
            else Freeze([pageScope]);
            // Annotation appearances: PDFium draws them with the page's resources as their parent and fallback. So are a
            // button's icons (/MK /I, /RI, /IX) when its appearance is made again.
            if (OutlineIO.Resolve(page.Elements["/Annots"]) is PdfArray annots)
                foreach (var a in annots.Elements)
                {
                    if (OutlineIO.Resolve(a) is not PdfDictionary annot) continue;
                    if (OutlineIO.Resolve(annot.Elements["/AP"]) is PdfDictionary ap)
                        foreach (var entry in ap.Elements.Values)
                            switch (OutlineIO.Resolve(entry))
                            {
                                case PdfDictionary { Stream: not null } stream:
                                    Enqueue(Form(stream, [pageScope], false, 1));
                                    break;
                                case PdfDictionary states:
                                    foreach (var s in states.Elements.Values)
                                        if (OutlineIO.Resolve(s) is PdfDictionary { Stream: not null } state) Enqueue(Form(state, [pageScope], false, 1));
                                    break;
                            }
                    if (OutlineIO.Resolve(annot.Elements["/MK"]) is PdfDictionary mk)
                        foreach (var key in (string[])["/I", "/RI", "/IX"])
                            if (OutlineIO.Resolve(mk.Elements[key]) is PdfDictionary { Stream: not null } icon && IsForm(icon))
                                Enqueue(Form(icon, [pageScope], false, 1));
                }

            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var item = pending.Dequeue();
                if (!Spend())
                {
                    // Out of budget: whatever is still to be read may look names up anywhere it could.
                    Freeze(item.Scopes);
                    while (pending.Count > 0) Freeze(pending.Dequeue().Scopes);
                    return;
                }
                var names = NamesOf(item.Streams, decoder);
                if (names is null)
                {
                    Freeze(item.Scopes);
                    continue;
                }
                // Device colour spaces are looked up as /Default… (ISO 32000-1 8.6.5.6) wherever content names or paints one.
                foreach (var name in DefaultColorSpaces) Use(item, ResourceKind.ColorSpace, name, anyObject: true);
                foreach (var (kind, name) in names) Use(item, kind, name);
            }
            return;

            bool Spend()
            {
                Work++;
                return ++work <= MaxResourceWorkPerPage;
            }

            void Enqueue(Item item)
            {
                foreach (var scope in item.Scopes) _resources.TryAdd(scope.Holder, scope.Resources);
                if (item.Depth > MaxResourceDepth || !Spend())
                {
                    Freeze(item.Scopes);
                    return;
                }
                if (queued.Add(new ItemKey(item))) pending.Enqueue(item);
            }

            // A form drawn by content looking names up in `scopes`: its own resources, else those of the content drawing
            // it, then the page's (or, under an over-approximated lookup, every scope of the content drawing it).
            Item Form(PdfDictionary form, Scope[] scopes, bool markAll, int depth)
            {
                var own = OutlineIO.Resolve(form.Elements["/Resources"]) as PdfDictionary;
                var first = own is null ? scopes[0] : new Scope(form, own);
                var chain = Chain([first], markAll ? scopes : scopes.Length > 1 ? scopes[1..] : [pageScope]);
                return new Item([form], chain, markAll, depth, !markAll ? chain.Length : own is null ? 0 : 1);
            }

            // Content PDFium draws with resources of its own, or failing that of what uses it (a glyph, a pattern cell,
            // a soft mask): every scope where it may look a name up, over-approximated.
            Item Painted(PdfDictionary stream, Scope? font, Item user)
            {
                var own = OutlineIO.Resolve(stream.Elements["/Resources"]) as PdfDictionary;
                var first = new List<Scope>();
                if (own is not null) first.Add(new Scope(stream, own));
                if (font is { } f) first.Add(f);
                // A glyph's own /Resources is not ISO 32000 (9.6.5: the font's): PDFium reads it, pdf.js and MuPDF read
                // the font's only. Neither is one every viewer takes, so neither is pruned to what the other holds.
                var definite = own is not null && font is not null ? 0 : first.Count;
                return new Item([stream], Chain(first, user.Scopes), true, user.Depth + 1, definite);
            }

            // Where a viewer finds the name: operators in the first scope having its kind of resource (PDFium's
            // FindResourceObj), a colour space given by an object in the first scope having the name
            // (`fallsThrough`). When that scope is one every viewer consults first, the name is kept there only.
            // Otherwise (an over-approximated lookup) the later scopes holding it as the same object keep it too.
            // A later scope that holds it as another object, or where the scope found lacks it, is frozen instead:
            // kept whole and checked for leaks, never pruned to an object a page left out may draw. `anyObject`: the
            // /Default… colour spaces, kept everywhere (every pruned copy keeps them anyway).
            void Use(Item item, ResourceKind kind, string name, bool fallsThrough = false, bool anyObject = false)
            {
                if (!Spend())
                {
                    Freeze(item.Scopes); // past the budget: where this name is looked up is not pruned
                    return;
                }
                var decided = false;
                var certain = false;
                var lacked = false; // a scope every viewer consults lacks the name (or its whole kind)
                PdfItem? found = null;
                for (var i = 0; i < item.Scopes.Length; i++)
                {
                    var scope = item.Scopes[i];
                    if (OutlineIO.Resolve(scope.Resources?.Elements[KeyOf(kind)]) is not PdfDictionary dict)
                    {
                        // A scope every viewer consults that lacks the whole kind lacks the name too: what a later scope
                        // holds by that name is a fallback some viewers take only (a Type 3 font's, a pattern's or a soft
                        // mask's own resources without that kind: ISO 32000-1 9.6.5, 8.7.3.3).
                        if (!decided && !anyObject && i < item.Definite) lacked = true;
                        continue;
                    }
                    var value = OutlineIO.Resolve(dict.Elements[name]);
                    if (anyObject)
                    {
                        var marked = Mark(scope.Holder, kind, name);
                        if (value is not null) Follow(item, scope, kind, value, marked);
                        continue;
                    }
                    if (!decided)
                    {
                        if (value is null && fallsThrough && i < item.Definite)
                        {
                            lacked = true;
                            continue; // looked for in the next scope
                        }
                        decided = true;
                        certain = i < item.Definite;
                        if (lacked && !certain && value is not null)
                        {
                            Freeze([scope]); // a fallback some viewers take only: kept whole, and checked for leaks
                            continue;
                        }
                        found = value;
                        var newly = Mark(scope.Holder, kind, name);
                        if (value is null) continue;
                        Follow(item, scope, kind, value, newly);
                        if (certain) return; // the one every viewer takes
                        continue;
                    }
                    if (value is null) continue; // nothing here to keep
                    if (!certain && found is not null && ReferenceEquals(value, found))
                    {
                        Follow(item, scope, kind, value, Mark(scope.Holder, kind, name));
                        continue;
                    }
                    Freeze([scope]); // not what the content draws: kept whole, and checked for leaks
                }
            }

            void Follow(Item item, Scope scope, ResourceKind kind, PdfItem value, bool newly)
            {
                switch (kind)
                {
                    case ResourceKind.XObject when value is PdfDictionary { Stream: not null } x:
                        if (IsForm(x))
                        {
                            Enqueue(Form(x, item.Scopes, item.MarkAll, item.Depth + 1));
                            ColorSpaceNames(item, (OutlineIO.Resolve(x.Elements["/Group"]) as PdfDictionary)?.Elements["/CS"]);
                        }
                        else ColorSpaceNames(item, x.Elements["/ColorSpace"]);
                        break;
                    case ResourceKind.Font when value is PdfDictionary font:
                        Type3(item, font);
                        break;
                    case ResourceKind.ExtGState when value is PdfDictionary state:
                        ExtGState(item, state);
                        break;
                    case ResourceKind.Pattern when value is PdfDictionary pattern:
                        if (pattern.Stream is not null) Enqueue(Painted(pattern, null, item));
                        if (OutlineIO.Resolve(pattern.Elements["/Shading"]) is PdfDictionary patternShading) ColorSpaceNames(item, patternShading.Elements["/ColorSpace"]);
                        if (OutlineIO.Resolve(pattern.Elements["/ExtGState"]) is PdfDictionary patternState) ExtGState(item, patternState);
                        break;
                    case ResourceKind.Shading when value is PdfDictionary shading:
                        ColorSpaceNames(item, shading.Elements["/ColorSpace"]);
                        break;
                    case ResourceKind.ColorSpace when newly:
                        // A colour space naming another, naming another …: followed a few levels (PDFium nests no
                        // deeper), past which where those names are looked up is not pruned.
                        if (colorSpaceNesting >= MaxColorSpaceNesting)
                        {
                            Freeze(Chain([scope], item.Scopes));
                            break;
                        }
                        colorSpaceNesting++;
                        try { ColorSpaceNames(item with { Scopes = Chain([scope], item.Scopes), Definite = 0 }, value); }
                        finally { colorSpaceNesting--; }
                        break;
                }
            }

            // A Type 3 font's glyphs are drawn as forms: their own resources, else the font's, else (PDFium) those of
            // the content using the font.
            void Type3(Item item, PdfDictionary font)
            {
                if ((OutlineIO.Resolve(font.Elements["/Subtype"]) as PdfName)?.Value != "/Type3" ||
                    OutlineIO.Resolve(font.Elements["/CharProcs"]) is not PdfDictionary procs)
                    return;
                var fontResources = OutlineIO.Resolve(font.Elements["/Resources"]) as PdfDictionary;
                Scope? fontScope = fontResources is null ? null : new Scope(font, fontResources);
                foreach (var p in procs.Elements.Values)
                {
                    if (!Spend())
                    {
                        Freeze(fontScope is { } f ? [f, .. item.Scopes] : item.Scopes);
                        return;
                    }
                    if (OutlineIO.Resolve(p) is PdfDictionary { Stream: not null } proc) Enqueue(Painted(proc, fontScope, item));
                }
            }

            // A soft mask's group is drawn as a form; a font set by the state may be a Type 3 one.
            void ExtGState(Item item, PdfDictionary state)
            {
                if (OutlineIO.Resolve(state.Elements["/SMask"]) is PdfDictionary mask && OutlineIO.Resolve(mask.Elements["/G"]) is PdfDictionary { Stream: not null } group)
                {
                    Enqueue(Painted(group, null, item));
                    ColorSpaceNames(item, (OutlineIO.Resolve(group.Elements["/Group"]) as PdfDictionary)?.Elements["/CS"]);
                }
                if (OutlineIO.Resolve(state.Elements["/Font"]) is PdfArray { Elements.Count: > 0 } setFont && OutlineIO.Resolve(setFont.Elements[0]) is PdfDictionary font)
                    Type3(item, font);
            }

            // PDFium looks a colour space given by name (an image's, a shading's, a group's, or one inside another colour
            // space: an indexed space's base, a pattern space's underlying one) up in the resources: every name in it is
            // kept as a colour space name wherever it may be looked up.
            void ColorSpaceNames(Item item, PdfItem? colorSpace)
            {
                var stack = new Stack<(PdfItem Item, int Depth)>();
                if (colorSpace is not null) stack.Push((colorSpace, 0));
                var scanned = 0;
                while (stack.Count > 0 && ++scanned <= MaxColorSpaceScan)
                {
                    var (next, depth) = stack.Pop();
                    switch (OutlineIO.Resolve(next))
                    {
                        case PdfName name:
                            Use(item, ResourceKind.ColorSpace, name.Value, fallsThrough: true);
                            break;
                        case PdfArray array when depth < 4:
                            foreach (var e in array.Elements) stack.Push((e, depth + 1));
                            break;
                        case PdfDictionary { Stream: null } dict when depth < 4:
                            foreach (var e in dict.Elements.Values)
                                if (e is not null) stack.Push((e, depth + 1));
                            break;
                        case PdfDictionary { Stream: not null } icc when depth < 4 && icc.Elements["/Alternate"] is { } alternate:
                            stack.Push((alternate, depth + 1));
                            break;
                    }
                }
                if (scanned > MaxColorSpaceScan) Freeze(item.Scopes);
            }
        }

        /// <summary>Gives every holder walked, and not frozen, a copy of its resources holding only the names drawn
        /// (/ProcSet and the /Default… colour spaces kept; keys no viewer looks names up in, and kinds of resource that
        /// are not a dictionary, dropped), when that drops anything. The objects named stay shared: only the dictionaries
        /// are new.
        /// <para>Linear in the names drawn, not in the names the dictionaries hold (one dictionary of many names shared
        /// by many pages); the walk's budgets bound those, and cancellation is checked as it goes.</para></summary>
        public void Prune(Cut cut, PdfDocument doc)
        {
            foreach (var (holder, resources) in _resources)
            {
                if (resources is null || _frozen.Contains(holder)) continue;
                if ((++Work & 1023) == 0) ct.ThrowIfCancellationRequested();
                _used.TryGetValue(holder, out var used);
                var changed = false;
                var copy = new PdfDictionary(doc);
                foreach (var key in resources.Elements.Keys)
                {
                    Work++;
                    var value = resources.Elements[key];
                    if (key == "/ProcSet")
                    {
                        copy.Elements[key] = value!;
                        continue;
                    }
                    if (KindOf(key) is not { } kind || OutlineIO.Resolve(value) is not PdfDictionary names)
                    {
                        // Nothing that draws looks names up there (not a kind of resource, or not a dictionary: PDFium
                        // finds nothing in it), so what it references is not drawn.
                        changed = true;
                        continue;
                    }
                    var kept = new PdfDictionary(doc);
                    if (used?.GetValueOrDefault(kind) is { } drawn)
                        foreach (var name in drawn)
                        {
                            if ((++Work & 4095) == 0) ct.ThrowIfCancellationRequested();
                            if (names.Elements[name] is { } entry) kept.Elements[name] = entry;
                        }
                    if (kind == ResourceKind.ColorSpace)
                        foreach (var name in DefaultColorSpaces)
                            if (names.Elements[name] is { } entry) kept.Elements[name] = entry;
                    if (kept.Elements.Count == names.Elements.Count) copy.Elements[key] = value!;
                    else
                    {
                        // Kept even when empty: content whose resources lack a kind looks its names up in the page's
                        // (PDFium), so dropping the kind would make a name it doesn't find here found there.
                        changed = true;
                        copy.Elements[key] = kept;
                    }
                }
                if (!changed) continue;
                Replaced[holder] = holder.Elements["/Resources"];
                cut.Set(holder, "/Resources", copy);
            }
        }

        private bool Mark(PdfDictionary holder, ResourceKind kind, string name)
        {
            if (!_used.TryGetValue(holder, out var kinds)) _used[holder] = kinds = [];
            if (!kinds.TryGetValue(kind, out var names)) kinds[kind] = names = [];
            return names.Add(name);
        }

        private void Freeze(Scope[] scopes)
        {
            foreach (var scope in scopes)
            {
                _resources.TryAdd(scope.Holder, scope.Resources);
                _frozen.Add(scope.Holder);
            }
        }

        /// <summary>The names <paramref name="streams"/> look up (one stream's are read once for every page), or null
        /// when the content can't be read as PDFium reads it.</summary>
        private List<(ResourceKind, string)>? NamesOf(IReadOnlyList<PdfDictionary> streams, PdfObjectEditService.ContentDecoder decoder)
        {
            if (streams.Count == 1 && _names.TryGetValue(streams[0], out var cached)) return cached;
            var bytes = new List<byte[]>(streams.Count);
            List<(ResourceKind, string)>? names = null;
            foreach (var stream in streams)
            {
                if (decoder.TryDecode(stream) is not { } decoded) goto done;
                bytes.Add(decoded);
            }
            var found = new HashSet<(ResourceKind, string)>();
            var walk = PageContentWalker.Walk(bytes, null, ct, null, (kind, name) => found.Add((kind, name)));
            if (walk is { PageProblem: null }) names = [.. found];
            done:
            if (streams.Count == 1) _names[streams[0]] = names;
            return names;
        }
    }

    /// <summary>A page's content streams, in order, or null when /Contents is not a stream or an array of streams.</summary>
    private static List<PdfDictionary>? ContentStreams(PdfPage page)
    {
        switch (OutlineIO.Resolve(page.Elements["/Contents"]))
        {
            case null:
                return [];
            case PdfDictionary { Stream: not null } one:
                return [one];
            case PdfArray array:
                var streams = new List<PdfDictionary>(array.Elements.Count);
                foreach (var e in array.Elements)
                {
                    if (OutlineIO.Resolve(e) is not PdfDictionary { Stream: not null } s) return null;
                    streams.Add(s);
                }
                return streams;
            default:
                return null;
        }
    }

    /// <summary>The page's resources: the nearest /Resources, its own or an ancestor's (inherited); null when that one
    /// is not a dictionary (PDFium's GetPageAttr takes the nearest whatever it is, then finds nothing in it).</summary>
    private static PdfDictionary? EffectiveResources(PdfPage page)
    {
        foreach (var node in PdfTreeWalk.SelfAndAncestors(page))
            if (OutlineIO.Resolve(node.Elements["/Resources"]) is { } resources)
                return resources as PdfDictionary;
        return null;
    }

    private static bool IsForm(PdfDictionary x) => x.Stream is not null && (OutlineIO.Resolve(x.Elements["/Subtype"]) as PdfName)?.Value == "/Form";

    /// <summary><paramref name="first"/>, then each scope of <paramref name="rest"/> whose holder is not already in.</summary>
    private static Scope[] Chain(IEnumerable<Scope> first, IEnumerable<Scope> rest)
    {
        var chain = new List<Scope>();
        foreach (var scope in first.Concat(rest))
            if (!chain.Exists(s => ReferenceEquals(s.Holder, scope.Holder))) chain.Add(scope);
        return [.. chain];
    }

    /// <summary>An item's identity for queuing it once: its streams, the holders of its scopes in order, and how names
    /// are kept (each compared by identity).</summary>
    private sealed class ItemKey(Item item) : IEquatable<ItemKey>
    {
        private readonly Item _item = item;

        public bool Equals(ItemKey? other) =>
            other is not null && _item.MarkAll == other._item.MarkAll &&
            _item.Streams.Count == other._item.Streams.Count && _item.Scopes.Length == other._item.Scopes.Length &&
            _item.Streams.Zip(other._item.Streams).All(p => ReferenceEquals(p.First, p.Second)) &&
            _item.Scopes.Zip(other._item.Scopes).All(p => ReferenceEquals(p.First.Holder, p.Second.Holder));

        public override bool Equals(object? obj) => Equals(obj as ItemKey);

        public override int GetHashCode() =>
            HashCode.Combine(_item.Streams.Count > 0 ? RuntimeHelpers.GetHashCode(_item.Streams[0]) : 0,
                RuntimeHelpers.GetHashCode(_item.Scopes[0].Holder), _item.Scopes.Length, _item.MarkAll);
    }
}
