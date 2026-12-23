namespace ExplorerPlus.Core.Viewing;

public abstract partial class Syntax
{
    private static readonly Dictionary<string, Syntax> ByName = new(StringComparer.OrdinalIgnoreCase);

    // null for plain text
    public static Syntax? For(string path)
    {
        var name = Path.GetFileName(path);
        var ext = Path.GetExtension(name);
        // app.log.1, app.log.2026-12-23
        if (ext.Length > 1 && char.IsAsciiDigit(ext[1]) && name.Contains(".log.", StringComparison.OrdinalIgnoreCase)) ext = ".log";
        return ByName.TryGetValue(name, out var syntax) || ByName.TryGetValue(ext, out syntax) ? syntax : null;
    }

    static Syntax()
    {
        Register(CLike("""
            abstract as async await base break case catch checked class const continue default delegate do else enum event explicit extern
            false finally fixed for foreach from get global goto if implicit in init interface internal is lock namespace new not null
            operator or and out override params partial private protected public readonly record ref required return sealed select set
            sizeof stackalloc static struct switch this throw true try typeof unchecked unsafe using value var virtual volatile when where while with yield
            """, "bool byte char decimal double dynamic float int long nint nuint object sbyte short string uint ulong ushort void",
            [new("$\"\"\"", "\"\"\"", true, '\0'), new("\"\"\"", "\"\"\"", true, '\0'), new("$@\"", "\"", true, '\0'), new("@\"", "\"", true, '\0'), new("$\"", "\""), new("\"", "\""), new("'", "'")], directives: true),
            ".cs", ".csx");
        Register(CLike("""
            abstract actual annotation as assert break by case catch class companion const constructor continue crossinline data def default do
            else enum expect extends external false final finally for fun given if implements implicit import in infix init inline inner instanceof
            interface internal is lateinit lazy match native new noinline null object open operator out override package permits private protected
            public record reified return sealed static strictfp super suspend switch synchronized tailrec this throw throws trait transient true
            try type typealias val var vararg volatile when where while with yield
            """, "boolean byte char double float int long short void String Boolean Byte Char Double Float Int Long Short Unit Any Object Integer List Map Set",
            [new("\"\"\"", "\"\"\"", true), new("\"", "\""), new("'", "'")]),
            ".java", ".kt", ".kts", ".scala", ".gradle", ".groovy");
        Register(CLike("""
            abstract as async await break case catch class const continue debugger declare default delete do else enum export extends false finally
            for from function get if implements import in infer instanceof interface is keyof let namespace new null of package private protected
            public readonly return satisfies set static super switch this throw true try type typeof undefined var void while with yield
            """, "any bigint boolean never number object string symbol unknown Array Date Error Map Promise Record Set",
            [new("`", "`", true), new("\"", "\""), new("'", "'")]),
            ".js", ".mjs", ".cjs", ".jsx", ".ts", ".tsx", ".mts", ".cts");
        Register(CLike("""
            alignas alignof asm auto break case catch class co_await co_return co_yield concept const consteval constexpr constinit const_cast
            continue decltype default delete do dynamic_cast else enum explicit export extern false final for friend goto if inline mutable
            namespace new noexcept nullptr operator override private protected public register reinterpret_cast requires restrict return sizeof
            static static_assert static_cast struct switch template this thread_local throw true try typedef typeid typename union using virtual
            volatile while NULL TRUE FALSE id self nil
            """, """
            bool char char8_t char16_t char32_t double float int long short signed unsigned void wchar_t size_t int8_t int16_t int32_t int64_t
            uint8_t uint16_t uint32_t uint64_t DWORD HANDLE HRESULT HWND BOOL LPCWSTR LPWSTR UINT WORD BYTE
            """, directives: true),
            ".c", ".h", ".cpp", ".cc", ".cxx", ".hpp", ".hxx", ".ino", ".m", ".mm", ".rc", ".glsl", ".hlsl");
        Register(CLike("""
            break case chan const continue default defer else fallthrough false for func go goto if import interface iota map nil package range
            return select struct switch true type var
            """, """
            any bool byte complex64 complex128 error float32 float64 int int8 int16 int32 int64 rune string uint uint8 uint16 uint32 uint64 uintptr
            """, [new("`", "`", true, '\0'), new("\"", "\""), new("'", "'")]), ".go");
        Register(new Code
        {
            LineComments = ["//"], BlockOpen = "/*", BlockClose = "*/", Lifetimes = true, Quotes = [new("r#\"", "\"#", true, '\0'), new("\"", "\"", true), new("'", "'")],
            Keywords = Words("""
                as async await break const continue crate dyn else enum extern false fn for if impl in let loop match mod move mut pub ref return
                self Self static struct super trait true type union unsafe use where while
                """),
            Types = Words("bool char f32 f64 i8 i16 i32 i64 i128 isize str u8 u16 u32 u64 u128 usize Box Option Result String Vec"),
        }, ".rs");
        Register(CLike("""
            abstract actor any as associatedtype async await break case catch class const continue convenience default defer deinit didSet do
            dynamic else enum export extends extension external factory fallthrough false fileprivate final finally for func get guard if implements
            import in indirect init inout internal is late lazy let library mixin mutating nil null on open operator optional override part private
            protocol public repeat required rethrow return self set some static struct subscript super switch this throw throws true try typealias
            typedef unowned var weak where while willSet with yield
            """, "Any Bool bool Character Double double Float Int int List Map num Object Set String void Void dynamic Future Stream",
            [new("\"\"\"", "\"\"\"", true), new("'''", "'''", true), new("\"", "\""), new("'", "'")]), ".swift", ".dart");
        Register(new Code
        {
            LineComments = ["//", "#"], BlockOpen = "/*", BlockClose = "*/",
            Keywords = Words("""
                abstract and array as break callable case catch class clone const continue declare default do echo else elseif empty enum extends
                false final finally fn for foreach function global goto if implements include include_once instanceof insteadof interface isset
                list match namespace new null or private protected public readonly require require_once return static switch throw trait true try
                unset use var while xor yield
                """, StringComparer.OrdinalIgnoreCase),
            Types = Words("bool float int iterable mixed never object string void"),
        }, ".php");
        Register(new Code
        {
            LineComments = ["#"], Quotes = [new("\"\"\"", "\"\"\"", true), new("'''", "'''", true), new("\"", "\""), new("'", "'")],
            Keywords = Words("""
                and as assert async await break case class continue def del elif else except False finally for from global if import in is lambda
                match None nonlocal not or pass raise return self True try while with yield
                """),
            Types = Words("bool bytes dict float frozenset int list object set str tuple"),
        }, ".py", ".pyw", ".pyi");
        Register(new Code
        {
            LineComments = ["#"], CommentNeedsSpace = true,
            Keywords = Words("""
                alias and begin break case class def defined do else elsif end ensure false for if in module next nil not or redo require rescue
                retry return self super then true undef unless until when while yield attr_accessor attr_reader attr_writer include extend private public
                """),
        }, ".rb", ".rake", "Gemfile", "Rakefile");
        Register(new Code
        {
            LineComments = ["#"], BlockOpen = "<#", BlockClose = "#>", CommentNeedsSpace = true,
            Quotes = [new("@\"", "\"@", true, '\0'), new("@'", "'@", true, '\0'), new("\"", "\"", true, '`'), new("'", "'", true, '\0')],
            Keywords = Words("""
                begin break catch class continue data do dynamicparam else elseif end enum exit filter finally for foreach from function if in
                param process return switch throw trap try until using while $true $false $null -eq -ne -gt -ge -lt -le -like -notlike -match
                -notmatch -contains -notcontains -in -notin -and -or -not -is -isnot -as -join -split -replace -f
                """, StringComparer.OrdinalIgnoreCase),
            WordChars = "-",
        }, ".ps1", ".psm1", ".psd1");
        Register(new Code
        {
            LineComments = ["#"], CommentNeedsSpace = true, Quotes = [new("\"", "\"", true), new("'", "'", true, '\0')],
            Keywords = Words("""
                alias break case continue declare do done echo elif else esac eval exec exit export fi for function if in local readonly return
                select set shift source then trap unset until while
                """),
        }, ".sh", ".bash", ".zsh", ".fish", ".bashrc", ".zshrc", ".profile");
        Register(new Code
        {
            StartComments = ["::", "rem ", "@rem "], Quotes = [new("\"", "\"", false, '\0')],
            Keywords = Words("""
                call cd chcp cls cmd copy defined del do echo else endlocal errorlevel exist exit for goto if in md mkdir move not off on pause popd
                pushd rd ren rmdir set setlocal shift start title type @echo
                """, StringComparer.OrdinalIgnoreCase),
        }, ".bat", ".cmd");
        Register(new Code
        {
            LineComments = ["--"], BlockOpen = "/*", BlockClose = "*/", Quotes = [new("'", "'", true, '\0'), new("\"", "\"", false, '\0')],
            Keywords = Words("""
                add all alter and any as asc begin between by cascade case check column commit constraint create cross cursor database declare
                default delete desc distinct drop else end except exec execute exists explain fetch for foreign from full function go grant group
                having if in index inner insert intersect into is join key left like limit merge not null offset on or order outer over partition
                primary procedure references replace return returning revoke right rollback row rows schema select set table then to top trigger
                truncate union unique update use using values view when where while with
                """, StringComparer.OrdinalIgnoreCase),
            Types = Words("""
                bigint binary bit blob boolean bytea char character clob date datetime datetime2 decimal double float int integer json jsonb
                money nchar number numeric nvarchar real serial smallint text time timestamp timestamptz tinyint uniqueidentifier uuid varbinary varchar varchar2 xml
                """, StringComparer.OrdinalIgnoreCase),
        }, ".sql", ".ddl", ".pks", ".pkb");
        Register(new Code
        {
            LineComments = ["--"], BlockOpen = "--[[", BlockClose = "]]", Quotes = [new("[[", "]]", true, '\0'), new("\"", "\""), new("'", "'")],
            Keywords = Words("and break do else elseif end false for function goto if in local nil not or repeat return self then true until while"),
        }, ".lua");
        Register(new Code
        {
            LineComments = ["'"], StartComments = ["rem "], Quotes = [new("\"", "\"", false, '\0')],
            Keywords = Words("""
                addhandler and andalso as boolean byref byte byval call case catch class const date dim do double each else elseif end enum
                error exit explicit false finally for function get goto if implements imports in inherits integer interface is isnot let long loop
                me mod module mybase new next not nothing object of on option optional or orelse overrides private property protected public
                readonly redim resume return select set shared single static step string structure sub then throw to true try until using wend
                when while with
                """, StringComparer.OrdinalIgnoreCase),
        }, ".vb", ".vbs", ".bas");
        Register(new Code
        {
            LineComments = ["//"], BlockOpen = "(*", BlockClose = "*)", Quotes = [new("\"\"\"", "\"\"\"", true, '\0'), new("\"", "\"", true)],
            Keywords = Words("""
                abstract and as assert base begin class default do done downto elif else end exception extern false finally for fun function if
                in inherit inline interface internal lazy let match member module mutable namespace new null of open or override private public rec
                return static then to true try type upcast use val void when while with yield
                """),
        }, ".fs", ".fsx", ".fsi");
        Register(new Code
        {
            LineComments = ["#"],
            Keywords = Words("break else FALSE for function if in Inf library NA NaN next NULL repeat return TRUE while"),
        }, ".r");
        Register(new Code
        {
            LineComments = ["//"], BlockOpen = "/*", BlockClose = "*/", NamesBeforeColon = true, WordChars = "-",
            Keywords = Words("@media @import @keyframes @font-face @supports @use @include @mixin @extend @if @else @each @for @function @return !important"),
        }, ".css", ".scss", ".less");
        Register(new Code
        {
            LineComments = ["//"], BlockOpen = "/*", BlockClose = "*/", NamesBeforeColon = true, Quotes = [new("\"", "\"")],
            Keywords = Words("true false null"),
        }, ".json", ".jsonc", ".json5", ".jsonl", ".ndjson", ".geojson", ".webmanifest", ".code-workspace", ".ipynb");
        Register(CLike("""
            enum extend extensions false fragment implements import input interface message mutation oneof on option optional package public query
            repeated required reserved returns rpc scalar schema service stream subscription syntax true type union
            """, "bool bytes double fixed32 fixed64 float int32 int64 sint32 sint64 string uint32 uint64 Boolean Float ID Int String"), ".proto");
        Register(new Code
        {
            LineComments = ["#"], Quotes = [new("\"\"\"", "\"\"\"", true), new("\"", "\"")],
            Keywords = Words("directive enum extend false fragment implements input interface mutation null on query scalar schema subscription true type union"),
            Types = Words("Boolean Float ID Int String"),
        }, ".gql", ".graphql");
        Register(new Code
        {
            LineComments = ["#"], CommentNeedsSpace = true,
            Keywords = Words("""
                add arg cmd copy define else elseif endfunction endif endforeach endmacro entrypoint env expose foreach from function healthcheck if
                ifdef ifeq ifndef ifneq include label macro message option project run set shell stopsignal user volume workdir
                """, StringComparer.OrdinalIgnoreCase),
        }, "Dockerfile", ".dockerfile", "Makefile", ".mk", ".cmake", "CMakeLists.txt");
        Register(new Markup(), ".xml", ".html", ".htm", ".xhtml", ".xaml", ".svg", ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".props", ".targets",
            ".resx", ".config", ".manifest", ".vue", ".svelte", ".wxs", ".xsd", ".xsl", ".xslt", ".slnx", ".nuspec", ".plist", ".rss", ".kml", ".gpx");
        Register(new KeyValue(['='], "#;"), ".ini", ".inf", ".cfg", ".conf", ".toml", ".env", ".reg", ".editorconfig", ".gitconfig", ".desktop");
        Register(new KeyValue(['=', ':'], "#!"), ".properties");
        Register(new KeyValue([':'], "#"), ".yml", ".yaml");
        Register(new Markdown(), ".md", ".markdown");
        Register(new Diff(), ".diff", ".patch");
        Register(new Log(), ".log", ".out", ".err", ".trace");
    }

    private static Code CLike(string keywords, string types, Quote[]? quotes = null, bool directives = false) => new()
    {
        LineComments = ["//"], BlockOpen = "/*", BlockClose = "*/", Keywords = Words(keywords), Types = Words(types),
        Quotes = quotes ?? [new("\"", "\""), new("'", "'")], Directives = directives,
    };

    private static HashSet<string> Words(string words, StringComparer? comparer = null) =>
        new(words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), comparer ?? StringComparer.Ordinal);

    private static void Register(Syntax syntax, params string[] names)
    {
        foreach (var name in names) ByName[name] = syntax;
    }
}
