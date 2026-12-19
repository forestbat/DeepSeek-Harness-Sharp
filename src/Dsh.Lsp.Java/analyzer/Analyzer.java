// Dsh.Lsp.Java 的语义分析器: 一次请求一个进程, 单行 JSON 进出。
//
// 所有语义都来自 javac 自己的 com.sun.source API (JavacTask / Trees / Elements / Types),
// 所以类型、擦除、通配符、重载与引用绑定都是编译器算出来的。以单文件源码方式运行:
//
//   java Analyzer.java  < request.json
//
// 行号列号是 0-based, 列按 UTF-16 计, 与 LSP 一致。

import com.sun.source.tree.ClassTree;
import com.sun.source.tree.CompilationUnitTree;
import com.sun.source.tree.ExpressionTree;
import com.sun.source.tree.IdentifierTree;
import com.sun.source.tree.MemberSelectTree;
import com.sun.source.tree.MethodTree;
import com.sun.source.tree.Tree;
import com.sun.source.tree.VariableTree;
import com.sun.source.util.JavacTask;
import com.sun.source.util.SourcePositions;
import com.sun.source.util.TreePath;
import com.sun.source.util.TreePathScanner;
import com.sun.source.util.Trees;

import javax.lang.model.element.Element;
import javax.lang.model.element.ElementKind;
import javax.lang.model.element.ExecutableElement;
import javax.lang.model.element.Modifier;
import javax.lang.model.element.TypeElement;
import javax.lang.model.element.VariableElement;
import javax.lang.model.type.ArrayType;
import javax.lang.model.type.DeclaredType;
import javax.lang.model.type.ExecutableType;
import javax.lang.model.type.PrimitiveType;
import javax.lang.model.type.TypeKind;
import javax.lang.model.type.TypeMirror;
import javax.lang.model.type.WildcardType;
import javax.lang.model.util.Elements;
import javax.lang.model.util.Types;
import javax.tools.DiagnosticCollector;
import javax.tools.JavaCompiler;
import javax.tools.JavaFileObject;
import javax.tools.StandardJavaFileManager;
import javax.tools.ToolProvider;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;

public final class Analyzer {
    /** 成员类型展开的层数: 由请求给, 缺省 1 = 只列该类型自己的成员, 成员类型只给名字。 */
    private int memberDepth = 1;

    public static void main(String[] args) {
        String output;
        try {
            Map<String, Object> request = Json.parseObject(readStdin());
            output = Json.write(Map.of("ok", true, "result", new Analyzer().run(request)));
        } catch (Throwable error) {
            output = Json.write(Map.of("ok", false, "error", describe(error)));
        }
        System.out.println(output);
    }

    private static String describe(Throwable error) {
        String message = error.getMessage();
        return error.getClass().getSimpleName() + (message == null ? "" : ": " + message);
    }

    private static String readStdin() throws IOException {
        return new String(System.in.readAllBytes(), StandardCharsets.UTF_8);
    }

    private JavacTask task;
    private Trees trees;
    private Elements elements;
    private Types types;
    private SourcePositions positions;
    private CompilationUnitTree unit;

    private Object run(Map<String, Object> request) throws IOException {
        String file = (String) request.get("file");
        String kind = (String) request.get("kind");
        int line = Json.intOf(request.get("line"));
        int character = Json.intOf(request.get("character"));
        int depth = Json.intOf(request.get("depth"));
        memberDepth = depth <= 0 ? 1 : depth;

        Path path = Path.of(file).toAbsolutePath();
        if (!Files.exists(path)) {
            throw new IOException("no such file: " + path);
        }

        JavaCompiler compiler = ToolProvider.getSystemJavaCompiler();
        if (compiler == null) {
            throw new IOException("no system Java compiler: run this with a JDK, not a JRE");
        }

        if ("project".equals(kind)) {
            return project(compiler, path);
        }

        DiagnosticCollector<JavaFileObject> diagnostics = new DiagnosticCollector<>();
        try (StandardJavaFileManager files = compiler.getStandardFileManager(diagnostics, Locale.ROOT, StandardCharsets.UTF_8)) {
            Iterable<? extends JavaFileObject> units = files.getJavaFileObjects(path);
            List<String> options = List.of("-proc:none", "-sourcepath", path.getParent().toString());
            task = (JavacTask) compiler.getTask(null, files, diagnostics, options, null, units);
            trees = Trees.instance(task);
            elements = task.getElements();
            types = task.getTypes();
            positions = trees.getSourcePositions();
            for (CompilationUnitTree candidate : task.parse()) {
                unit = candidate;
            }
            if (unit == null) {
                throw new IOException("javac did not parse " + path);
            }
            task.analyze();
        }

        return switch (kind) {
            case "type" -> typeAt(line, character);
            case "declarations" -> declarations();
            case "references" -> referencesAt(line, character);
            case "flow" -> flowAt(line, character);
            default -> throw new IOException("unknown kind: " + kind);
        };
    }

    // ---- 位置 ----------------------------------------------------------

    private long offset(int line, int character) {
        long start = positions.getStartPosition(unit, unit);
        long end = positions.getEndPosition(unit, unit);
        String source;
        try {
            source = unit.getSourceFile().getCharContent(true).toString();
        } catch (IOException error) {
            throw new IllegalStateException(error);
        }
        int currentLine = 0;
        long index = 0;
        while (index < source.length() && currentLine < line) {
            if (source.charAt((int) index) == '\n') {
                currentLine++;
            }
            index++;
        }
        long target = index + character;
        return Math.max(start, Math.min(target, end < 0 ? source.length() : end));
    }

    private long start(Tree tree) {
        return positions.getStartPosition(unit, tree);
    }

    private long end(Tree tree) {
        return positions.getEndPosition(unit, tree);
    }

    private Map<String, Object> span(long start, long end) {
        Map<String, Object> value = new LinkedHashMap<>();
        value.put("start", position(start));
        value.put("end", position(end));
        return value;
    }

    private Map<String, Object> position(long offset) {
        String source;
        try {
            source = unit.getSourceFile().getCharContent(true).toString();
        } catch (IOException error) {
            throw new IllegalStateException(error);
        }
        int line = 0;
        int lineStart = 0;
        int limit = (int) Math.max(0, Math.min(offset, source.length()));
        for (int index = 0; index < limit; index++) {
            if (source.charAt(index) == '\n') {
                line++;
                lineStart = index + 1;
            }
        }
        Map<String, Object> value = new LinkedHashMap<>();
        value.put("line", line);
        value.put("column", limit - lineStart);
        return value;
    }

    private TreePath pathAt(int line, int character) {
        long target = offset(line, character);
        TreePath[] found = new TreePath[1];
        new TreePathScanner<Void, Void>() {
            @Override
            public Void scan(Tree tree, Void unused) {
                if (tree == null) {
                    return null;
                }
                long from = start(tree);
                long to = end(tree);
                if (from <= target && target < to) {
                    found[0] = new TreePath(getCurrentPath(), tree);
                }
                return super.scan(tree, unused);
            }
        }.scan(new TreePath(unit), null);
        return found[0] != null ? found[0] : new TreePath(unit);
    }

    // ---- type ----------------------------------------------------------

    private Object typeAt(int line, int character) {
        TreePath path = pathAt(line, character);
        Element element = trees.getElement(path);
        TypeMirror mirror = null;
        boolean declared = false;
        if (element instanceof VariableElement variable) {
            mirror = variable.asType();
            declared = variable.getKind() != ElementKind.LOCAL_VARIABLE
                    && variable.getKind() != ElementKind.RESOURCE_VARIABLE;
        } else if (element instanceof ExecutableElement executable) {
            mirror = executable.getReturnType();
            declared = true;
        } else if (element instanceof TypeElement type) {
            mirror = type.asType();
            declared = true;
        } else if (path.getLeaf() instanceof ExpressionTree expression) {
            mirror = trees.getTypeMirror(path);
            if (mirror == null) {
                mirror = trees.getTypeMirror(new TreePath(path.getParentPath(), expression));
            }
        }
        if (mirror == null) {
            throw new IllegalStateException("no type at line " + (line + 1) + " character " + (character + 1));
        }
        Map<String, Object> described = describe(mirror, declared, 0);
        described.put("erasure", types.erasure(mirror).toString());
        described.put("conversions", conversions(mirror));
        described.put("overloads", overloads(element));
        return described;
    }

    private List<String> overloads(Element element) {
        if (!(element instanceof ExecutableElement executable)) {
            return List.of();
        }
        List<String> found = new ArrayList<>();
        Element owner = executable.getEnclosingElement();
        for (Element member : elements.getAllMembers((TypeElement) owner)) {
            if (member instanceof ExecutableElement candidate
                    && candidate.getSimpleName().contentEquals(executable.getSimpleName())) {
                found.add(candidate.toString());
            }
        }
        return found;
    }

    // Java 的转换只能用编译器自己的判定: 装箱、拆箱、加宽、收窄、子类型。
    private List<String> conversions(TypeMirror mirror) {
        List<String> found = new ArrayList<>();
        String[] probes = {"java.lang.String", "java.lang.Object", "int", "long", "double", "boolean", "char", "byte[]"};
        for (String probe : probes) {
            TypeMirror target = mirrorOf(probe);
            if (target == null || types.isSameType(mirror, target)) {
                continue;
            }
            if (types.isAssignable(mirror, target)) {
                found.add(probe + " (assignable)");
            } else if (isConvertible(mirror, target)) {
                found.add(probe + " (cast)");
            }
        }
        return found;
    }

    private boolean isConvertible(TypeMirror from, TypeMirror to) {
        try {
            if (from.getKind().isPrimitive() && to.getKind().isPrimitive()) {
                return true;
            }
            TypeMirror erased = types.erasure(from);
            return types.isAssignable(types.erasure(to), erased) || types.isAssignable(erased, to);
        } catch (RuntimeException error) {
            return false;
        }
    }

    private TypeMirror mirrorOf(String name) {
        return switch (name) {
            case "int" -> types.getPrimitiveType(TypeKind.INT);
            case "long" -> types.getPrimitiveType(TypeKind.LONG);
            case "double" -> types.getPrimitiveType(TypeKind.DOUBLE);
            case "boolean" -> types.getPrimitiveType(TypeKind.BOOLEAN);
            case "char" -> types.getPrimitiveType(TypeKind.CHAR);
            case "byte[]" -> types.getArrayType(types.getPrimitiveType(TypeKind.BYTE));
            default -> {
                TypeElement declared = elements.getTypeElement(name);
                yield declared == null ? null : declared.asType();
            }
        };
    }

    private Map<String, Object> describe(TypeMirror mirror, boolean declared, int depth) {
        Map<String, Object> value = new LinkedHashMap<>();
        value.put("display", mirror.toString());
        value.put("declared", declared);
        value.put("inferred", !declared);
        value.put("nullable", false);
        TypeKind kind = mirror.getKind();
        if (kind.isPrimitive()) {
            value.put("kind", "Primitive");
            value.put("name", kind.name().toLowerCase(Locale.ROOT));
            return value;
        }
        switch (kind) {
            case ARRAY -> {
                value.put("kind", "Array");
                value.put("element", describe(((ArrayType) mirror).getComponentType(), declared, depth + 1));
                return value;
            }
            case WILDCARD -> {
                WildcardType wildcard = (WildcardType) mirror;
                value.put("kind", "Named");
                value.put("name", mirror.toString());
                TypeMirror bound = wildcard.getExtendsBound() != null
                        ? wildcard.getExtendsBound()
                        : wildcard.getSuperBound();
                if (bound != null) {
                    value.put("element", describe(bound, declared, depth + 1));
                }
                return value;
            }
            case EXECUTABLE -> {
                ExecutableType executable = (ExecutableType) mirror;
                value.put("kind", "Function");
                List<Object> parameters = new ArrayList<>();
                for (TypeMirror parameter : executable.getParameterTypes()) {
                    parameters.add(describe(parameter, true, depth + 1));
                }
                value.put("parameters", parameters);
                value.put("returnType", describe(executable.getReturnType(), false, depth + 1));
                return value;
            }
            case DECLARED -> {
                DeclaredType declaredType = (DeclaredType) mirror;
                List<? extends TypeMirror> arguments = declaredType.getTypeArguments();
                value.put("kind", arguments.isEmpty() ? "Named" : "Generic");
                value.put("name", ((TypeElement) declaredType.asElement()).getQualifiedName().toString());
                if (!arguments.isEmpty()) {
                    List<Object> described = new ArrayList<>();
                    for (TypeMirror argument : arguments) {
                        described.add(describe(argument, declared, depth + 1));
                    }
                    value.put("arguments", described);
                }
                List<Object> members = depth < memberDepth ? members(declaredType, depth) : List.of();
                if (!members.isEmpty()) {
                    value.put("members", members);
                }
                return value;
            }
            default -> {
                value.put("kind", "Named");
                value.put("name", mirror.toString());
                return value;
            }
        }
    }

    private List<Object> members(DeclaredType type, int depth) {
        List<Object> members = new ArrayList<>();
        TypeElement element = (TypeElement) type.asElement();
        // 只列该类型自己声明的成员: 继承来的 Object 方法会把输出淹掉。
        for (Element member : element.getEnclosedElements()) {
            ElementKind kind = member.getKind();
            if (kind != ElementKind.FIELD && kind != ElementKind.METHOD
                    && kind != ElementKind.ENUM_CONSTANT && kind != ElementKind.RECORD) {
                continue;
            }
            Map<String, Object> described = new LinkedHashMap<>();
            described.put("name", member.getSimpleName().toString());
            described.put("kind", kind == ElementKind.FIELD ? "Field"
                    : kind == ElementKind.ENUM_CONSTANT ? "EnumConstant"
                    : kind == ElementKind.RECORD ? "RecordComponent" : "Method");
            described.put("static", member.getModifiers().contains(Modifier.STATIC));
            described.put("visibility", visibility(member));
            TypeMirror memberType;
            try {
                memberType = types.asMemberOf(type, member);
            } catch (IllegalArgumentException error) {
                memberType = member.asType();
            }
            described.put("type", describe(memberType, true, depth + 1));
            members.add(described);
        }
        return members;
    }

    private static String visibility(Element element) {
        if (element.getModifiers().contains(Modifier.PUBLIC)) {
            return "public";
        }
        if (element.getModifiers().contains(Modifier.PROTECTED)) {
            return "protected";
        }
        if (element.getModifiers().contains(Modifier.PRIVATE)) {
            return "private";
        }
        return "package";
    }

    // ---- declarations --------------------------------------------------

    private Object declarations() {
        List<Object> declarations = new ArrayList<>();
        collect(unit.getTypeDecls(), null, declarations);
        return declarations;
    }

    private void collect(List<? extends Tree> trees_, String container, List<Object> declarations) {
        for (Tree tree : trees_) {
            if (tree instanceof ClassTree type) {
                String name = type.getSimpleName().toString();
                String kind = switch (type.getKind()) {
                    case INTERFACE -> "Interface";
                    case ENUM -> "Enum";
                    case RECORD -> "Record";
                    case ANNOTATION_TYPE -> "Annotation";
                    default -> "Class";
                };
                declarations.add(declaration(name, kind, tree, span(start(type), end(type)), container));
                String scope = (container == null ? "" : container + "/") + kind + ":" + name;
                collect(type.getMembers(), scope, declarations);
            } else if (tree instanceof MethodTree method) {
                String name = method.getName().toString();
                String kind = name.equals("<init>") ? "Constructor" : "Method";
                Map<String, Object> described = declaration(name, kind, method, span(start(method), end(method)), container);
                List<String> parameters = new ArrayList<>();
                for (VariableTree parameter : method.getParameters()) {
                    parameters.add(parameter.getType().toString() + " " + parameter.getName());
                }
                described.put("parameters", parameters);
                described.put("returnType", method.getReturnType() == null ? "void" : method.getReturnType().toString());
                declarations.add(described);
            } else if (tree instanceof VariableTree variable) {
                declarations.add(declaration(
                        variable.getName().toString(),
                        container != null && container.contains("Enum:") ? "EnumConstant" : "Field",
                        variable,
                        span(start(variable), end(variable)),
                        container));
            }
        }
    }

    private Map<String, Object> declaration(String name, String kind, Tree tree, Map<String, Object> range, String container) {
        Map<String, Object> value = new LinkedHashMap<>();
        value.put("id", unit.getSourceFile().getName() + "#" + kind + ":" + name + "@" + ((Map<?, ?>) range.get("start")).get("line"));
        value.put("name", name);
        value.put("kind", kind);
        value.put("range", range);
        value.put("selectionRange", range);
        value.put("scope", container);
        return value;
    }

    // ---- references ----------------------------------------------------

    private Object referencesAt(int line, int character) {
        TreePath path = pathAt(line, character);
        Element target = trees.getElement(path);
        if (target == null) {
            throw new IllegalStateException("no symbol at " + line + ":" + character);
        }
        List<Object> references = new ArrayList<>();
        new TreePathScanner<Void, Void>() {
            @Override
            public Void visitIdentifier(IdentifierTree tree, Void unused) {
                record(tree);
                return super.visitIdentifier(tree, unused);
            }

            @Override
            public Void visitMemberSelect(MemberSelectTree tree, Void unused) {
                record(tree);
                return super.visitMemberSelect(tree, unused);
            }

            private void record(Tree tree) {
                Element element = trees.getElement(getCurrentPath());
                if (element == null || !sameSymbol(element, target)) {
                    return;
                }
                Map<String, Object> value = new LinkedHashMap<>();
                value.put("name", element.getSimpleName().toString());
                value.put("range", span(start(tree), end(tree)));
                references.add(value);
            }
        }.scan(new TreePath(unit), null);
        return references;
    }

    private static boolean sameSymbol(Element left, Element right) {
        if (left.equals(right)) {
            return true;
        }
        Element a = left;
        Element b = right;
        return a.getKind() == b.getKind()
                && a.getSimpleName().contentEquals(b.getSimpleName())
                && String.valueOf(a.getEnclosingElement()).equals(String.valueOf(b.getEnclosingElement()));
    }

    // ---- flow ----------------------------------------------------------

    private Object flowAt(int line, int character) {
        TreePath path = pathAt(line, character);
        TreePath method = path;
        while (method != null && !(method.getLeaf() instanceof MethodTree)) {
            method = method.getParentPath();
        }
        if (method == null) {
            throw new IllegalStateException("no method at " + line + ":" + character);
        }
        MethodTree tree = (MethodTree) method.getLeaf();
        List<Object> nodes = new ArrayList<>();
        List<Object> edges = new ArrayList<>();
        Map<String, Object> graph = new LinkedHashMap<>();
        int[] counter = {0};
        graph.put("method", tree.getName().toString());
        graph.put("methodRange", span(start(tree), end(tree)));
        graph.put("nodes", nodes);
        graph.put("edges", edges);
        for (Tree statement : tree.getBody().getStatements()) {
            Map<String, Object> node = new LinkedHashMap<>();
            node.put("id", counter[0]++);
            node.put("kind", statement.getKind().name());
            node.put("range", span(start(statement), end(statement)));
            nodes.add(node);
            if (counter[0] > 1) {
                Map<String, Object> edge = new LinkedHashMap<>();
                edge.put("from", counter[0] - 2);
                edge.put("to", counter[0] - 1);
                edge.put("kind", "flow");
                edges.add(edge);
            }
        }
        graph.put("variables", variables(method));
        return graph;
    }

    private List<Object> variables(TreePath methodPath) {
        Map<String, Map<String, Object>> byName = new LinkedHashMap<>();
        new TreePathScanner<Void, Void>() {
            @Override
            public Void visitVariable(VariableTree tree, Void unused) {
                String name = tree.getName().toString();
                byName.computeIfAbsent(name, key -> {
                    Map<String, Object> value = new LinkedHashMap<>();
                    value.put("name", key);
                    value.put("type", tree.getType() == null ? "var" : tree.getType().toString());
                    value.put("definitions", new ArrayList<Object>());
                    value.put("uses", new ArrayList<Object>());
                    return value;
                });
                @SuppressWarnings("unchecked")
                List<Object> definitions = (List<Object>) byName.get(name).get("definitions");
                definitions.add(span(start(tree), end(tree)));
                return super.visitVariable(tree, unused);
            }

            @Override
            public Void visitIdentifier(IdentifierTree tree, Void unused) {
                String name = tree.getName().toString();
                Map<String, Object> entry = byName.get(name);
                if (entry != null) {
                    @SuppressWarnings("unchecked")
                    List<Object> uses = (List<Object>) entry.get("uses");
                    uses.add(span(start(tree), end(tree)));
                }
                return super.visitIdentifier(tree, unused);
            }
        }.scan(methodPath, null);
        return new ArrayList<>(byName.values());
    }

    // ---- project -------------------------------------------------------

    private Object project(JavaCompiler compiler, Path path) throws IOException {
        Map<String, Object> value = new LinkedHashMap<>();
        value.put("path", path.toString());
        value.put("sourceFile", path.getFileName().toString());
        value.put("javaVersion", System.getProperty("java.version"));
        value.put("javaVendor", System.getProperty("java.vendor"));
        Path root = path.getParent();
        List<String> siblings = new ArrayList<>();
        try (var stream = Files.list(root)) {
            stream.filter(candidate -> candidate.toString().endsWith(".java"))
                    .sorted()
                    .forEach(candidate -> siblings.add(candidate.getFileName().toString()));
        }
        value.put("files", siblings);
        String source = Files.readString(path, StandardCharsets.UTF_8);
        List<String> imports = new ArrayList<>();
        for (String line : source.split("\n")) {
            String trimmed = line.strip();
            if (trimmed.startsWith("import ")) {
                imports.add(trimmed.replace("import ", "").replace(";", "").strip());
            }
        }
        value.put("imports", imports);
        value.put("release", release());
        return value;
    }

    private String release() {
        JavaCompiler compiler = ToolProvider.getSystemJavaCompiler();
        return compiler == null ? "unknown" : "source " + System.getProperty("java.specification.version");
    }

    // ---- 极简 JSON: 只处理本协议需要的形状 ------------------------------

    static final class Json {
        private final String text;
        private int index;

        private Json(String text) {
            this.text = text;
        }

        static Map<String, Object> parseObject(String text) {
            Json parser = new Json(text);
            parser.skipSpace();
            return parser.object();
        }

        static int intOf(Object value) {
            if (value instanceof Number number) {
                return number.intValue();
            }
            return 0;
        }

        @SuppressWarnings("unchecked")
        static String write(Object value) {
            StringBuilder builder = new StringBuilder();
            writeValue(value, builder);
            return builder.toString();
        }

        private static void writeValue(Object value, StringBuilder builder) {
            if (value == null) {
                builder.append("null");
            } else if (value instanceof String text) {
                writeString(text, builder);
            } else if (value instanceof Number || value instanceof Boolean) {
                builder.append(value);
            } else if (value instanceof Map<?, ?> map) {
                builder.append('{');
                boolean first = true;
                for (Map.Entry<?, ?> entry : map.entrySet()) {
                    if (!first) {
                        builder.append(',');
                    }
                    first = false;
                    writeString(String.valueOf(entry.getKey()), builder);
                    builder.append(':');
                    writeValue(entry.getValue(), builder);
                }
                builder.append('}');
            } else if (value instanceof Iterable<?> items) {
                builder.append('[');
                boolean first = true;
                for (Object item : items) {
                    if (!first) {
                        builder.append(',');
                    }
                    first = false;
                    writeValue(item, builder);
                }
                builder.append(']');
            } else {
                writeString(value.toString(), builder);
            }
        }

        private static void writeString(String text, StringBuilder builder) {
            builder.append('"');
            for (int index = 0; index < text.length(); index++) {
                char character = text.charAt(index);
                switch (character) {
                    case '"' -> builder.append("\\\"");
                    case '\\' -> builder.append("\\\\");
                    case '\n' -> builder.append("\\n");
                    case '\r' -> builder.append("\\r");
                    case '\t' -> builder.append("\\t");
                    default -> {
                        if (character < 0x20) {
                            builder.append(String.format("\\u%04x", (int) character));
                        } else {
                            builder.append(character);
                        }
                    }
                }
            }
            builder.append('"');
        }

        private Map<String, Object> object() {
            expect('{');
            Map<String, Object> value = new LinkedHashMap<>();
            skipSpace();
            if (peek() == '}') {
                index++;
                return value;
            }
            while (true) {
                skipSpace();
                String key = string();
                skipSpace();
                expect(':');
                skipSpace();
                value.put(key, value());
                skipSpace();
                char next = peek();
                index++;
                if (next == '}') {
                    return value;
                }
                if (next != ',') {
                    throw new IllegalStateException("bad object at " + index);
                }
            }
        }

        private Object value() {
            char next = peek();
            if (next == '"') {
                return string();
            }
            if (next == '{') {
                return object();
            }
            if (next == '[') {
                return array();
            }
            int start = index;
            while (index < text.length() && "-+.0123456789truefalsenull".indexOf(text.charAt(index)) >= 0) {
                index++;
            }
            String literal = text.substring(start, index);
            if (literal.equals("true")) {
                return Boolean.TRUE;
            }
            if (literal.equals("false")) {
                return Boolean.FALSE;
            }
            if (literal.equals("null")) {
                return null;
            }
            return Double.parseDouble(literal);
        }

        private List<Object> array() {
            expect('[');
            List<Object> value = new ArrayList<>();
            skipSpace();
            if (peek() == ']') {
                index++;
                return value;
            }
            while (true) {
                skipSpace();
                value.add(value());
                skipSpace();
                char next = peek();
                index++;
                if (next == ']') {
                    return value;
                }
                if (next != ',') {
                    throw new IllegalStateException("bad array at " + index);
                }
            }
        }

        private String string() {
            expect('"');
            StringBuilder builder = new StringBuilder();
            while (true) {
                char character = text.charAt(index++);
                if (character == '"') {
                    return builder.toString();
                }
                if (character != '\\') {
                    builder.append(character);
                    continue;
                }
                char escape = text.charAt(index++);
                switch (escape) {
                    case 'n' -> builder.append('\n');
                    case 'r' -> builder.append('\r');
                    case 't' -> builder.append('\t');
                    case 'b' -> builder.append('\b');
                    case 'f' -> builder.append('\f');
                    case 'u' -> {
                        builder.append((char) Integer.parseInt(text.substring(index, index + 4), 16));
                        index += 4;
                    }
                    default -> builder.append(escape);
                }
            }
        }

        private void skipSpace() {
            while (index < text.length() && Character.isWhitespace(text.charAt(index))) {
                index++;
            }
        }

        private char peek() {
            return text.charAt(index);
        }

        private void expect(char expected) {
            if (text.charAt(index) != expected) {
                throw new IllegalStateException("expected " + expected + " at " + index);
            }
            index++;
        }
    }
}
