// Package main is the Go semantic analyzer behind Dsh.Lsp.Go.
//
// One request per process, one line of JSON in and one line out. Everything it
// reports comes from go/types, go/ast and go/cfg through golang.org/x/tools, so
// types, bindings, references and the control-flow graph are the toolchain's own
// answers rather than text from a language server.
package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"

	"go/ast"
	"go/token"
	"go/types"

	"golang.org/x/tools/go/ast/astutil"
	"golang.org/x/tools/go/cfg"
	"golang.org/x/tools/go/packages"
)

type request struct {
	Kind      string `json:"kind"`
	File      string `json:"file"`
	Line      int    `json:"line"`
	Character int    `json:"character"`
	Depth     int    `json:"depth"`
}

type position struct {
	Line   int `json:"line"`
	Column int `json:"column"`
}

type span struct {
	Start position `json:"start"`
	End   position `json:"end"`
}

type member struct {
	Name     string  `json:"name"`
	Kind     string  `json:"kind"`
	Type     *shape  `json:"type,omitempty"`
	Embedded bool    `json:"embedded,omitempty"`
}

type shape struct {
	Display    string   `json:"display"`
	Kind       string   `json:"kind"`
	Name       string   `json:"name,omitempty"`
	Nullable   bool     `json:"nullable"`
	Declared   bool     `json:"declared"`
	Inferred   bool     `json:"inferred"`
	Element    *shape   `json:"element,omitempty"`
	Elements   []shape  `json:"elements,omitempty"`
	Arguments  []shape  `json:"arguments,omitempty"`
	Parameters []shape  `json:"parameters,omitempty"`
	ReturnType *shape   `json:"returnType,omitempty"`
	Members    []member `json:"members,omitempty"`
	Overloads  []string `json:"signatures,omitempty"`
	Converts   []string `json:"conversions,omitempty"`
}

type declaration struct {
	ID       string   `json:"id"`
	Name     string   `json:"name"`
	Kind     string   `json:"kind"`
	Range    span     `json:"range"`
	Selected span     `json:"selectionRange"`
	Scope    string   `json:"scope,omitempty"`
	TypeVars []string `json:"genericParameters,omitempty"`
	Exported bool     `json:"exported"`
}

type reference struct {
	Name string `json:"name"`
	Span span   `json:"range"`
	Def  *span  `json:"definition,omitempty"`
}

type flowNode struct {
	ID    int      `json:"id"`
	Kind  string   `json:"kind"`
	Spans []span   `json:"operations"`
}

type flowEdge struct {
	From int    `json:"from"`
	To   int    `json:"to"`
	Kind string `json:"kind"`
}

type flowVariable struct {
	Name string `json:"name"`
	Defs []span `json:"definitions"`
	Uses []span `json:"uses"`
}

type flow struct {
	Entry     int            `json:"entry"`
	Exit      int            `json:"exit"`
	Nodes     []flowNode     `json:"nodes"`
	Edges     []flowEdge     `json:"edges"`
	Variables []flowVariable `json:"variables"`
}

type project struct {
	Path        string            `json:"path"`
	Package     string            `json:"package"`
	Module      string            `json:"module"`
	Files       []string          `json:"files"`
	Imports     []string          `json:"imports"`
	GoVersion   string            `json:"goVersion"`
	Environment map[string]string `json:"environment,omitempty"`
	Error       string            `json:"error,omitempty"`
}

type result struct {
	ok    bool
	value any
	err   error
}

func fail(err error) {
	out, _ := json.Marshal(map[string]any{"ok": false, "error": err.Error()})
	os.Stdout.Write(out)
}

func succeed(value any) {
	out, err := json.Marshal(map[string]any{"ok": true, "result": value})
	if err != nil {
		fail(err)
		return
	}
	os.Stdout.Write(out)
}

func main() {
	raw, err := io.ReadAll(os.Stdin)
	if err != nil {
		fail(err)
		return
	}
	var req request
	if err := json.Unmarshal(raw, &req); err != nil {
		fail(err)
		return
	}
	value, err := run(req)
	if err != nil {
		fail(err)
		return
	}
	succeed(value)
}

func run(req request) (any, error) {
	file, err := filepath.Abs(req.File)
	if err != nil {
		return nil, err
	}
	loaded, err := load(file)
	if err != nil {
		return nil, err
	}
	switch req.Kind {
	case "type":
		return describeAt(loaded, file, req.Line, req.Character, req.Depth)
	case "declarations":
		return declarationsOf(loaded, file)
	case "references":
		return referencesAt(loaded, file, req.Line, req.Character)
	case "flow":
		return flowAt(loaded, file, req.Line, req.Character)
	case "project":
		return projectOf(loaded, file)
	}
	return nil, fmt.Errorf("unknown kind: %s", req.Kind)
}

// loaded is the package set plus the single file under analysis.
type loaded struct {
	pkg  *packages.Package
	file *ast.File
	text *token.File
	path string
}

func load(path string) (*loaded, error) {
	config := &packages.Config{
		Mode: packages.NeedName | packages.NeedFiles | packages.NeedCompiledGoFiles |
			packages.NeedSyntax | packages.NeedTypes | packages.NeedTypesInfo |
			packages.NeedImports | packages.NeedDeps | packages.NeedModule,
		Dir:   filepath.Dir(path),
		Tests: false,
	}
	pkgs, err := packages.Load(config, ".")
	if err != nil {
		return nil, err
	}
	if len(pkgs) == 0 {
		return nil, fmt.Errorf("no package found for %s", path)
	}
	pkg := pkgs[0]
	if len(pkg.Errors) > 0 && pkg.TypesInfo == nil {
		return nil, fmt.Errorf("%s", pkg.Errors[0].Msg)
	}
	for index, syntax := range pkg.Syntax {
		name := pkg.Fset.Position(syntax.Pos()).Filename
		if !sameFile(name, path) {
			continue
		}
		if index >= len(pkg.CompiledGoFiles) && index >= len(pkg.GoFiles) {
			continue
		}
		return &loaded{pkg: pkg, file: syntax, text: pkg.Fset.File(syntax.Pos()), path: path}, nil
	}
	return nil, fmt.Errorf("%s is not part of package %s", path, pkg.PkgPath)
}

func sameFile(left, right string) bool {
	if left == right {
		return true
	}
	leftAbs, leftErr := filepath.Abs(left)
	rightAbs, rightErr := filepath.Abs(right)
	return leftErr == nil && rightErr == nil && strings.EqualFold(leftAbs, rightAbs)
}

func (l *loaded) span(start, end token.Pos) span {
	return span{Start: l.position(start), End: l.position(end)}
}

// position reports a 0-based line and a byte column; the caller turns the column
// into UTF-16 units, which is what LSP uses.
func (l *loaded) position(at token.Pos) position {
	located := l.pkg.Fset.Position(at)
	return position{Line: located.Line - 1, Column: located.Column - 1}
}

func (l *loaded) posAt(line, column int) (token.Pos, error) {
	if line < 0 || line >= l.text.LineCount() {
		return token.NoPos, fmt.Errorf("line %d is outside the file", line)
	}
	start := l.text.LineStart(line + 1)
	pos := start + token.Pos(column)
	if limit := l.text.Pos(l.text.Size()); pos > limit {
		pos = limit
	}
	return pos, nil
}

func (l *loaded) enclosing(line, column int) ([]ast.Node, error) {
	pos, err := l.posAt(line, column)
	if err != nil {
		return nil, err
	}
	path, _ := astutil.PathEnclosingInterval(l.file, pos, pos)
	if len(path) == 0 {
		return nil, fmt.Errorf("nothing at line %d character %d", line+1, column+1)
	}
	return path, nil
}

// objectAt returns the Go object the position names, preferring the identifier
// the toolchain resolved over any enclosing expression.
func (l *loaded) objectAt(path []ast.Node) (types.Object, ast.Node) {
	info := l.pkg.TypesInfo
	for _, node := range path {
		if ident, ok := node.(*ast.Ident); ok {
			if object := info.ObjectOf(ident); object != nil {
				return object, ident
			}
		}
	}
	for _, node := range path {
		expression, ok := node.(ast.Expr)
		if !ok {
			continue
		}
		if object := info.ObjectOf(nodeOf(expression)); object != nil {
			return object, node
		}
	}
	return nil, nil
}

func nodeOf(expression ast.Expr) *ast.Ident {
	if ident, ok := expression.(*ast.Ident); ok {
		return ident
	}
	return nil
}

func describeAt(l *loaded, file string, line, column, depth int) (any, error) {
	path, err := l.enclosing(line, column)
	if err != nil {
		return nil, err
	}
	info := l.pkg.TypesInfo
	var target types.Type
	declared := false
	for _, node := range path {
		expression, ok := node.(ast.Expr)
		if !ok {
			continue
		}
		if tv, ok := info.Types[expression]; ok && tv.Type != nil {
			target = tv.Type
			declared = tv.IsType()
			break
		}
	}
	if target == nil {
		if object, _ := l.objectAt(path); object != nil {
			target = object.Type()
			_, declared = object.(*types.TypeName)
		}
	}
	if target == nil {
		return nil, fmt.Errorf("no type at line %d character %d", line+1, column+1)
	}
	if depth <= 0 {
		depth = defaultMemberDepth
	}
	described := describe(types.RelativeTo(l.pkg.Types), target, declared, depth, map[types.Type]bool{})
	described.Converts = conversions(target)
	return described, nil
}

// defaultMemberDepth: 1 lists the type's own members and renders member types by name only.
const defaultMemberDepth = 1

func describe(qualifier types.Qualifier, target types.Type, declared bool, depth int, visiting map[types.Type]bool) *shape {
	display := types.TypeString(target, qualifier)
	described := &shape{
		Display:  display,
		Kind:     "Named",
		Name:     nameOf(target),
		Nullable: nullable(target),
		Declared: declared,
		Inferred: !declared,
	}
	// visiting is the current expansion path: a self-referential type (Node -> *Node)
	// would otherwise recurse until the Go runtime's stack guard kills the process.
	key := types.Unalias(target)
	if visiting[key] {
		return described
	}
	visiting[key] = true
	defer delete(visiting, key)
	switch typed := key.(type) {
	case *types.Basic:
		described.Kind = "Primitive"
		described.Name = typed.Name()
		return described
	case *types.Pointer:
		described.Kind = "Pointer"
		described.Element = describe(qualifier, typed.Elem(), declared, depth, visiting)
		return described
	case *types.Slice:
		described.Kind = "Array"
		described.Element = describe(qualifier, typed.Elem(), declared, depth, visiting)
		return described
	case *types.Array:
		described.Kind = "Array"
		described.Element = describe(qualifier, typed.Elem(), declared, depth, visiting)
		return described
	case *types.Chan:
		described.Kind = "Named"
		described.Element = describe(qualifier, typed.Elem(), declared, depth, visiting)
		return described
	case *types.Map:
		described.Kind = "Named"
		described.Arguments = []shape{
			*describe(qualifier, typed.Key(), declared, depth, visiting),
			*describe(qualifier, typed.Elem(), declared, depth, visiting),
		}
		return described
	case *types.Signature:
		described.Kind = "Function"
		if depth <= 0 {
			return described
		}
		for index := 0; index < typed.Params().Len(); index++ {
			described.Parameters = append(described.Parameters, *describe(qualifier, typed.Params().At(index).Type(), true, depth, visiting))
		}
		results := typed.Results()
		if results.Len() == 1 {
			described.ReturnType = describe(qualifier, results.At(0).Type(), false, depth, visiting)
		} else if results.Len() > 1 {
			described.Kind = "Tuple"
			for index := 0; index < results.Len(); index++ {
				described.Elements = append(described.Elements, *describe(qualifier, results.At(index).Type(), false, depth, visiting))
			}
		}
		return described
	case *types.Named:
		if arguments := typed.TypeArgs(); arguments != nil && arguments.Len() > 0 {
			described.Kind = "Generic"
			for index := 0; index < arguments.Len(); index++ {
				described.Arguments = append(described.Arguments, *describe(qualifier, arguments.At(index), declared, depth, visiting))
			}
		}
		if depth > 0 {
			described.Members = membersOf(qualifier, typed, depth-1, visiting)
		}
		return described
	case *types.Struct:
		if depth > 0 {
			described.Members = structMembers(qualifier, typed, depth-1, visiting)
		}
		return described
	case *types.Interface:
		if depth > 0 {
			described.Members = interfaceMembers(qualifier, typed, depth-1, visiting)
		}
		return described
	case *types.TypeParam:
		described.Kind = "Named"
		return described
	}
	return described
}

func nameOf(target types.Type) string {
	switch typed := types.Unalias(target).(type) {
	case *types.Named:
		return typed.Obj().Name()
	case *types.Basic:
		return typed.Name()
	}
	return ""
}

// Go 的零值语义里只有指针、接口、切片、映射、通道、函数可以为 nil。
func nullable(target types.Type) bool {
	switch types.Unalias(target).(type) {
	case *types.Pointer, *types.Interface, *types.Slice, *types.Map, *types.Chan, *types.Signature:
		return true
	case *types.Basic:
		return types.Unalias(target).(*types.Basic).Kind() == types.UnsafePointer
	}
	return false
}

func membersOf(qualifier types.Qualifier, named *types.Named, depth int, visiting map[types.Type]bool) []member {
	if named.TypeArgs() != nil && named.TypeArgs().Len() > 0 {
		// 泛型实例的成员用实例化后的类型, 否则类型参数不会代入。
		if instance, ok := named.Underlying().(*types.Struct); ok {
			return structMembers(qualifier, instance, depth, visiting)
		}
	}
	switch underlying := named.Underlying().(type) {
	case *types.Struct:
		return structMembers(qualifier, underlying, depth, visiting)
	case *types.Interface:
		return interfaceMembers(qualifier, underlying, depth, visiting)
	}
	return nil
}

func structMembers(qualifier types.Qualifier, structure *types.Struct, depth int, visiting map[types.Type]bool) []member {
	members := make([]member, 0, structure.NumFields())
	for index := 0; index < structure.NumFields(); index++ {
		field := structure.Field(index)
		members = append(members, member{
			Name:     field.Name(),
			Kind:     "Field",
			Type:     describe(qualifier, field.Type(), true, depth, visiting),
			Embedded: field.Embedded(),
		})
	}
	return members
}

func interfaceMembers(qualifier types.Qualifier, iface *types.Interface, depth int, visiting map[types.Type]bool) []member {
	members := make([]member, 0, iface.NumMethods())
	for index := 0; index < iface.NumMethods(); index++ {
		method := iface.Method(index)
		members = append(members, member{
			Name: method.Name(),
			Kind: "Method",
			Type: describe(qualifier, method.Type(), true, depth, visiting),
		})
	}
	return members
}

// conversions 是 go/types 的 ConvertibleTo 判定, 不是猜出来的。
func conversions(target types.Type) []string {
	probes := []string{"string", "int", "int64", "float64", "bool", "byte", "rune", "error", "any"}
	results := make([]string, 0, len(probes))
	for _, name := range probes {
		probe := types.Universe.Lookup(name)
		if probe == nil {
			continue
		}
		probeType := probe.Type()
		if types.Identical(target, probeType) {
			continue
		}
		if types.ConvertibleTo(target, probeType) {
			results = append(results, name)
		}
	}
	return results
}

func declarationsOf(l *loaded, file string) (any, error) {
	declarations := make([]declaration, 0, 64)
	var visit func(node ast.Node, scope string)
	visit = func(node ast.Node, scope string) {
		switch typed := node.(type) {
		case *ast.FuncDecl:
			kind := "Function"
			functionScope := scope
			if typed.Recv != nil && len(typed.Recv.List) > 0 {
				kind = "Method"
				functionScope = scope + "/Type:" + receiverName(typed.Recv.List[0].Type)
			}
			declarations = append(declarations, l.declaration(typed.Name.Name, kind, typed, typed.Name, functionScope, typed.Type.TypeParams))
			for _, parameter := range typed.Type.Params.List {
				for _, name := range parameter.Names {
					declarations = append(declarations, l.declaration(name.Name, "Parameter", parameter, name, functionScope, nil))
				}
			}
			if typed.Body != nil {
				visit(typed.Body, functionScope+"/"+kind+":"+typed.Name.Name)
			}
			return
		case *ast.GenDecl:
			kind := strings.Title(strings.ToLower(typed.Tok.String()))
			for _, spec := range typed.Specs {
				switch item := spec.(type) {
				case *ast.TypeSpec:
					declarations = append(declarations, l.declaration(item.Name.Name, kind, item, item.Name, scope, item.TypeParams))
					if structure, ok := item.Type.(*ast.InterfaceType); ok {
						for _, field := range structure.Methods.List {
							if len(field.Names) == 0 {
								continue
							}
							declarations = append(declarations, l.declaration(field.Names[0].Name, "Method", field, field.Names[0], scope+"/Type:"+item.Name.Name, nil))
						}
					}
					return
				case *ast.ValueSpec:
					for _, name := range item.Names {
						declarations = append(declarations, l.declaration(name.Name, kind, item, name, scope, nil))
					}
					return
				}
			}
		}
		ast.Inspect(node, func(child ast.Node) bool {
			if child == nil || child == node {
				return child == node
			}
			visit(child, scope)
			return false
		})
	}
	visit(l.file, "")
	return declarations, nil
}

// receiverName 取方法接收者的类型名: 去掉指针与泛型实参。
func receiverName(expression ast.Expr) string {
	switch typed := expression.(type) {
	case *ast.StarExpr:
		return receiverName(typed.X)
	case *ast.IndexExpr:
		return receiverName(typed.X)
	case *ast.IndexListExpr:
		return receiverName(typed.X)
	case *ast.Ident:
		return typed.Name
	}
	return "?"
}

func (l *loaded) declaration(name, kind string, node ast.Node, nameNode *ast.Ident, scope string, typeParams *ast.FieldList) declaration {	declared := declaration{
		ID:       fmt.Sprintf("%s#%s:%s", l.path, kind, name),
		Name:     name,
		Kind:     kind,
		Range:    l.span(node.Pos(), node.End()),
		Selected: l.span(nameNode.Pos(), nameNode.End()),
		Scope:    scope,
		Exported: ast.IsExported(name),
	}
	if typeParams != nil {
		for _, field := range typeParams.List {
			for _, identifier := range field.Names {
				declared.TypeVars = append(declared.TypeVars, identifier.Name)
			}
		}
	}
	return declared
}

func referencesAt(l *loaded, file string, line, column int) (any, error) {
	path, err := l.enclosing(line, column)
	if err != nil {
		return nil, err
	}
	target, _ := l.objectAt(path)
	if target == nil {
		return nil, fmt.Errorf("no symbol at %d:%d", line, column)
	}
	info := l.pkg.TypesInfo
	definition := definitionOf(l, target)
	references := make([]reference, 0, 32)
	for _, syntax := range l.pkg.Syntax {
		ast.Inspect(syntax, func(node ast.Node) bool {
			identifier, ok := node.(*ast.Ident)
			if !ok {
				return true
			}
			if info.Uses[identifier] != target && info.Defs[identifier] != target {
				return true
			}
			references = append(references, reference{
				Name: identifier.Name,
				Span: l.span(identifier.Pos(), identifier.End()),
				Def:  definition,
			})
			return true
		})
	}
	return references, nil
}

func definitionOf(l *loaded, object types.Object) *span {
	if object == nil || object.Pos() == token.NoPos {
		return nil
	}
	end := object.Pos() + token.Pos(len(object.Name()))
	defined := l.span(object.Pos(), end)
	return &defined
}

func flowAt(l *loaded, file string, line, column int) (any, error) {
	path, err := l.enclosing(line, column)
	if err != nil {
		return nil, err
	}
	var body *ast.BlockStmt
	var function ast.Node
	for _, node := range path {
		switch typed := node.(type) {
		case *ast.FuncDecl:
			body, function = typed.Body, typed
		case *ast.FuncLit:
			if body == nil {
				body, function = typed.Body, typed
			}
		}
		if body != nil {
			break
		}
	}
	if body == nil {
		return nil, fmt.Errorf("no function body at %d:%d", line, column)
	}

	graph := cfg.New(body, func(call *ast.CallExpr) bool { return true })
	nodes := make([]flowNode, 0, len(graph.Blocks))
	for index, block := range graph.Blocks {
		kind := "Statement"
		if index == 0 {
			kind = "Entry"
		} else if index == len(graph.Blocks)-1 {
			kind = "Exit"
		}
		spans := make([]span, 0, len(block.Nodes))
		for _, statement := range block.Nodes {
			spans = append(spans, l.span(statement.Pos(), statement.End()))
		}
		nodes = append(nodes, flowNode{ID: index, Kind: kind, Spans: spans})
	}
	edges := make([]flowEdge, 0, len(graph.Blocks))
	for index, block := range graph.Blocks {
		for _, successor := range block.Succs {
			edges = append(edges, flowEdge{From: index, To: blockIndex(graph.Blocks, successor), Kind: "flow"})
		}
	}
	return flow{
		Entry:     0,
		Exit:      len(graph.Blocks) - 1,
		Nodes:     nodes,
		Edges:     edges,
		Variables: defUse(l, function),
	}, nil
}

func blockIndex(blocks []*cfg.Block, target *cfg.Block) int {
	for index, block := range blocks {
		if block == target {
			return index
		}
	}
	return -1
}

// defUse 只收参数与局部变量: 函数名、类型名、导入的包名也是 types.Object,
// 但它们不是这里的变量。
func defUse(l *loaded, function ast.Node) []flowVariable {
	info := l.pkg.TypesInfo
	order := make([]string, 0, 16)
	byName := make(map[string]*flowVariable)
	collect := func(identifiers map[*ast.Ident]types.Object, defined bool) {
		for identifier, object := range identifiers {
			if _, isVariable := object.(*types.Var); !isVariable || !within(function, identifier) {
				continue
			}
			variable := variableOf(byName, &order, object.Name())
			located := l.span(identifier.Pos(), identifier.End())
			if defined {
				variable.Defs = append(variable.Defs, located)
			} else {
				variable.Uses = append(variable.Uses, located)
			}
		}
	}
	collect(info.Defs, true)
	collect(info.Uses, false)

	variables := make([]flowVariable, 0, len(order))
	for _, name := range order {
		variables = append(variables, *byName[name])
	}
	return variables
}

func variableOf(byName map[string]*flowVariable, order *[]string, name string) *flowVariable {
	if existing, ok := byName[name]; ok {
		return existing
	}
	created := &flowVariable{Name: name}
	byName[name] = created
	*order = append(*order, name)
	return created
}

func within(function ast.Node, node ast.Node) bool {
	return node.Pos() >= function.Pos() && node.End() <= function.End()
}

func projectOf(l *loaded, file string) (any, error) {
	described := project{
		Path:      l.pkg.PkgPath,
		Package:   l.pkg.Name,
		Files:     l.pkg.CompiledGoFiles,
		GoVersion: l.pkg.TypesInfo.FileVersions[l.file],
	}
	for _, imported := range l.pkg.Imports {
		described.Imports = append(described.Imports, imported.PkgPath)
	}
	if l.pkg.Module != nil {
		described.Module = l.pkg.Module.Path
		if l.pkg.Module.Dir != "" {
			described.Path = l.pkg.Module.Dir
		}
	}
	return described, nil
}
