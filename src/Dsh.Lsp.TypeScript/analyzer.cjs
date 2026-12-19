'use strict';

/*
 * TypeScript / JavaScript 语义分析器: 一次请求一个进程, 单行 JSON 进出。
 *
 * 所有语义都来自官方编译器 API (Program / TypeChecker / tsconfig), 本脚本只做位置查找与形状转换。
 * 行列表号是 0-based UTF-16 code unit, 与 LSP 一致。
 */

const fs = require('fs');
const path = require('path');

function readRequest() {
  const chunks = [];
  const buffer = Buffer.alloc(65536);
  for (;;) {
    let count;
    try {
      count = fs.readSync(0, buffer, 0, buffer.length, null);
    } catch (error) {
      if (error.code === 'EAGAIN') continue;
      throw error;
    }
    if (count === 0) break;
    chunks.push(buffer.subarray(0, count));
  }
  const text = Buffer.concat(chunks).toString('utf8').trim();
  if (text.length === 0) throw new Error('empty request');
  return JSON.parse(text);
}

function loadTypeScript(compilerPath) {
  if (compilerPath && fs.existsSync(compilerPath)) return require(compilerPath);
  try {
    return require('typescript');
  } catch (error) {
    throw new Error(`cannot load the TypeScript compiler: ${error.message}`);
  }
}

function positionOf(sourceFile, offset) {
  const located = sourceFile.getLineAndCharacterOfPosition(offset);
  return { line: located.line, character: located.character };
}

function rangeOf(sourceFile, node) {
  return { start: positionOf(sourceFile, node.getStart(sourceFile)), end: positionOf(sourceFile, node.getEnd()) };
}

/** 包住一个位置的最小节点。 */
function nodeAt(sourceFile, position) {
  let best = null;
  const visit = (node) => {
    if (position < node.getStart(sourceFile) || position >= node.getEnd()) return;
    best = node;
    node.forEachChild(visit);
  };
  visit(sourceFile);
  return best;
}

function symbolOf(checker, node) {
  let symbol = checker.getSymbolAtLocation(node);
  if (!symbol && node.parent) symbol = checker.getSymbolAtLocation(node.parent);
  if (symbol && symbol.getFlags() & 2097152) symbol = checker.getAliasedSymbol(symbol); /* ts.SymbolFlags.Alias */
  return symbol || null;
}

/** 类型拼写: 递归类型会让 NoTruncation 的打印无限展开打到 JS 栈上限, 失败时退回默认截断。 */
function typeText(ts, checker, type, atNode) {
  try {
    return checker.typeToString(type, atNode, ts.TypeFormatFlags.NoTruncation);
  } catch (error) {
    return checker.typeToString(type, atNode);
  }
}

function signatureText(ts, checker, signature, atNode) {
  try {
    return checker.signatureToString(signature, atNode, ts.TypeFormatFlags.NoTruncation);
  } catch (error) {
    return checker.signatureToString(signature, atNode);
  }
}

/** 下一层类型: 展开层数减一, 环检测沿用同一条路径。 */
function childState(state) {
  return { remaining: state.remaining - 1, visiting: state.visiting };
}

function describeType(ts, checker, type, atNode, declared, state) {
  const flags = type.flags;
  const display = typeText(ts, checker, type, atNode);
  const result = { display, kind: 'Unknown', declared: Boolean(declared), inferred: !declared, nullable: false };
  const nullish = (candidate) => (candidate.flags & (ts.TypeFlags.Null | ts.TypeFlags.Undefined | ts.TypeFlags.Void)) !== 0;
  const deeper = state.remaining > 0;

  if (flags & ts.TypeFlags.Union) {
    const parts = type.types || [];
    result.kind = 'Union';
    result.nullable = parts.some(nullish);
    if (deeper) {
      result.elements = parts
        .filter((part) => !nullish(part))
        .map((part) => describeType(ts, checker, part, atNode, declared, childState(state)));
    }
    return result;
  }
  if (flags & ts.TypeFlags.Intersection) {
    result.kind = 'Intersection';
    if (deeper) {
      result.elements = (type.types || []).map((part) => describeType(ts, checker, part, atNode, declared, childState(state)));
    }
    return result;
  }
  if (checker.isTupleType && checker.isTupleType(type)) {
    result.kind = 'Tuple';
    if (deeper) {
      result.elements = (type.typeArguments || []).map((part) => describeType(ts, checker, part, atNode, declared, childState(state)));
    }
    return result;
  }
  if (checker.isArrayType && checker.isArrayType(type)) {
    result.kind = 'Array';
    const element = (type.typeArguments || [])[0];
    result.element = deeper && element
      ? describeType(ts, checker, element, atNode, declared, childState(state))
      : null;
    return result;
  }
  const signatures = type.getCallSignatures ? type.getCallSignatures() : [];
  if (signatures.length > 0) {
    result.kind = 'Function';
    if (!deeper) return result;
    result.parameters = signatures[0].getParameters().map((parameter) => {
      const declaration = parameter.valueDeclaration || (parameter.declarations && parameter.declarations[0]);
      const parameterType = declaration ? checker.getTypeOfSymbolAtLocation(parameter, declaration) : null;
      return parameterType ? describeType(ts, checker, parameterType, atNode, true, childState(state)) : null;
    }).filter(Boolean);
    const returnType = signatures[0].getReturnType();
    result.returnType = returnType
      ? describeType(ts, checker, returnType, atNode, false, childState(state))
      : null;
    return result;
  }

  const primitives = [
    [ts.TypeFlags.String, 'string'], [ts.TypeFlags.Number, 'number'], [ts.TypeFlags.Boolean, 'boolean'],
    [ts.TypeFlags.BigInt, 'bigint'], [ts.TypeFlags.ESSymbol, 'symbol'],
  ];
  for (const [flag, name] of primitives) {
    if (flags & flag) { result.kind = 'Primitive'; result.name = name; return result; }
  }
  if (nullish(type)) { result.kind = 'Primitive'; result.name = display; result.nullable = true; return result; }

  const symbol = type.aliasSymbol || type.getSymbol();
  const typeArguments = type.aliasTypeArguments || type.typeArguments || [];
  result.kind = typeArguments.length > 0 ? 'Generic' : 'Named';
  result.name = symbol ? symbol.getName() : display;
  if (!deeper) return result;
  const key = typeof type.id === 'number' ? type.id : type;
  if (state.visiting.has(key)) return result;
  state.visiting.add(key);
  try {
    if (typeArguments.length > 0) {
      result.arguments = typeArguments.map((argument) =>
        describeType(ts, checker, argument, atNode, declared, childState(state)));
    }
    const properties = checker.getPropertiesOfType ? checker.getPropertiesOfType(type) : [];
    if (properties.length > 0) {
      result.members = properties.slice(0, 200).map((property) => {
        const declaration = property.valueDeclaration || (property.declarations && property.declarations[0]);
        const propertyType = declaration ? checker.getTypeOfSymbolAtLocation(property, declaration) : null;
        return {
          name: property.getName(),
          kind: symbolKind(ts, property),
          optional: (property.getFlags() & 16777216) !== 0, /* ts.SymbolFlags.Optional */
          type: propertyType ? describeType(ts, checker, propertyType, atNode, true, childState(state)) : null,
        };
      });
    }
    return result;
  } finally {
    state.visiting.delete(key);
  }
}

function symbolKind(ts, symbol) {
  const flags = symbol.getFlags();
  if (flags & ts.SymbolFlags.Method) return 'Method';
  if (flags & ts.SymbolFlags.GetAccessor) return 'Getter';
  if (flags & ts.SymbolFlags.SetAccessor) return 'Setter';
  if (flags & ts.SymbolFlags.Property) return 'Property';
  if (flags & ts.SymbolFlags.Class) return 'Class';
  if (flags & ts.SymbolFlags.Interface) return 'Interface';
  if (flags & ts.SymbolFlags.EnumMember) return 'EnumMember';
  if (flags & ts.SymbolFlags.Enum) return 'Enum';
  if (flags & ts.SymbolFlags.Function) return 'Function';
  if (flags & ts.SymbolFlags.TypeAlias) return 'TypeAlias';
  const declaration = symbol.valueDeclaration || (symbol.declarations && symbol.declarations[0]);
  return declaration ? (ts.SyntaxKind[declaration.kind] || 'Unknown') : 'Unknown';
}

function analyzeType(ts, checker, sourceFile, position, depth) {
  const node = nodeAt(sourceFile, position);
  if (!node) return null;
  const symbol = symbolOf(checker, node);
  const declaration = symbol && symbol.valueDeclaration ? symbol.valueDeclaration : null;
  const type = declaration
    ? checker.getTypeOfSymbolAtLocation(symbol, declaration)
    : checker.getTypeAtLocation(node);
  if (!type) return null;
  const levels = depth > 0 ? depth : 1;
  const result = describeType(ts, checker, type, node.parent || node, Boolean(declaration),
    { remaining: levels, visiting: new Set() });

  const signatures = [];
  if (symbol && symbol.declarations) {
    for (const candidate of symbol.declarations) {
      const usable = ts.isFunctionDeclaration(candidate) || ts.isMethodDeclaration(candidate)
        || ts.isMethodSignature(candidate) || ts.isCallSignatureDeclaration(candidate)
        || ts.isConstructorDeclaration(candidate);
      if (!usable) continue;
      const signature = checker.getSignatureFromDeclaration(candidate);
      if (!signature) continue;
      signatures.push({
        signature: signatureText(ts, checker, signature, candidate),
        parameters: signature.getParameters().map((parameter) => ({
          name: parameter.getName(),
          optional: (parameter.getFlags() & 16777216) !== 0,
          type: typeText(ts, checker,
            checker.getTypeOfSymbolAtLocation(parameter, parameter.valueDeclaration || candidate), candidate),
        })),
        returnType: typeText(ts, checker, signature.getReturnType(), candidate),
      });
    }
  }
  if (signatures.length > 0) result.signatures = signatures;
  return result;
}

/** 声明类型 vs 该位置被流分析收窄后的类型: 这是 TypeScript 最独特的类型系统行为。 */
function analyzeNarrowing(ts, checker, sourceFile, position) {
  const node = nodeAt(sourceFile, position);
  if (!node) return null;
  const symbol = symbolOf(checker, node);
  if (!symbol) return null;
  const declaration = symbol.valueDeclaration || (symbol.declarations && symbol.declarations[0]);
  if (!declaration) return null;
  const declared = checker.getTypeOfSymbolAtLocation(symbol, declaration);
  const narrowed = checker.getTypeAtLocation(node);
  if (!declared || !narrowed) return null;
  const declaredText = checker.typeToString(declared, declaration, ts.TypeFormatFlags.NoTruncation);
  const narrowedText = checker.typeToString(narrowed, node.parent || node, ts.TypeFormatFlags.NoTruncation);
  return {
    symbol: symbol.getName(),
    declared: declaredText,
    narrowed: narrowedText,
    changed: declaredText !== narrowedText,
    range: rangeOf(sourceFile, node),
  };
}

function collectDeclarations(ts, sourceFile) {
  const declarations = [];
  const uri = sourceFile.fileName;

  const visibilityOf = (node) => {
    const modifiers = ts.canHaveModifiers && ts.canHaveModifiers(node) ? ts.getModifiers(node) : node.modifiers;
    if (!modifiers) return null;
    for (const modifier of modifiers) {
      const text = ts.SyntaxKind[modifier.kind];
      if (text === 'ExportKeyword') return 'export';
      if (text === 'PrivateKeyword') return 'private';
      if (text === 'ProtectedKeyword') return 'protected';
    }
    return null;
  };

  const visit = (node, container) => {
    let nextContainer = container;
    const record = (nameNode, kind) => {
      const name = nameNode.getText(sourceFile);
      const range = rangeOf(sourceFile, node);
      const id = `${uri}#${kind}:${name}@${range.start.line}:${range.start.character}`;
      declarations.push({
        id,
        name,
        kind,
        range,
        selectionRange: rangeOf(sourceFile, nameNode),
        containerId: container,
        genericParameters: node.typeParameters
          ? node.typeParameters.map((parameter) => parameter.getText(sourceFile))
          : null,
        visibility: visibilityOf(node),
      });
      nextContainer = `${container ? `${container}/` : ''}${kind}:${name}`;
    };

    if (ts.isClassDeclaration(node) && node.name) record(node.name, 'Class');
    else if (ts.isInterfaceDeclaration(node)) record(node.name, 'Interface');
    else if (ts.isEnumDeclaration(node)) record(node.name, 'Enum');
    else if (ts.isTypeAliasDeclaration(node)) record(node.name, 'TypeAlias');
    else if (ts.isFunctionDeclaration(node) && node.name) record(node.name, 'Function');
    else if ((ts.isMethodDeclaration(node) || ts.isMethodSignature(node)) && node.name) record(node.name, 'Method');
    else if ((ts.isPropertyDeclaration(node) || ts.isPropertySignature(node)) && node.name) record(node.name, 'Property');
    else if (ts.isVariableDeclaration(node) && ts.isIdentifier(node.name)) record(node.name, 'Variable');

    node.forEachChild((child) => visit(child, nextContainer));
  };

  visit(sourceFile, null);
  return declarations;
}

function sameSymbol(symbol, target, targetDeclarations) {
  if (symbol === target) return true;
  const declarations = symbol.declarations || [];
  if (declarations.length === 0 || targetDeclarations.length === 0) return false;
  return declarations.some((declaration) => targetDeclarations.some((candidate) =>
    candidate.pos === declaration.pos
    && candidate.end === declaration.end
    && candidate.getSourceFile().fileName === declaration.getSourceFile().fileName));
}

function findReferences(ts, program, checker, sourceFile, position) {
  const node = nodeAt(sourceFile, position);
  if (!node) return [];
  const target = symbolOf(checker, node);
  if (!target) return [];
  const targetDeclarations = target.declarations || [];
  const references = [];
  for (const file of program.getSourceFiles()) {
    if (file.isDeclarationFile) continue;
    const visit = (candidate) => {
      if (ts.isIdentifier(candidate)) {
        const symbol = symbolOf(checker, candidate);
        if (symbol && sameSymbol(symbol, target, targetDeclarations)) {
          references.push({
            name: symbol.getName(),
            uri: file.fileName,
            range: rangeOf(file, candidate),
            definition: targetDeclarations.length > 0
              ? rangeOf(targetDeclarations[0].getSourceFile(), targetDeclarations[0])
              : null,
          });
        }
      }
      candidate.forEachChild(visit);
    };
    visit(file);
  }
  return references;
}

function buildFlow(ts, sourceFile, position) {
  let fn = nodeAt(sourceFile, position);
  while (fn && !ts.isFunctionDeclaration(fn) && !ts.isFunctionExpression(fn)
         && !ts.isArrowFunction(fn) && !ts.isMethodDeclaration(fn)) {
    if (fn === sourceFile) return null;
    fn = fn.parent;
  }
  if (!fn || !fn.body) return null;

  const nodes = [];
  const edges = [];
  let counter = 0;
  const add = (kind, statement) => {
    const id = counter++;
    nodes.push({
      id,
      kind,
      operations: statement
        ? [{ kind: ts.SyntaxKind[statement.kind] || 'Statement', range: rangeOf(sourceFile, statement) }]
        : [],
    });
    return id;
  };
  const link = (from, to, kind) => {
    if (from !== null && from !== undefined && to !== null && to !== undefined) edges.push({ from, to, kind });
  };

  const entry = add('Entry', null);
  const exit = add('Exit', null);

  /* 结构化遍历: 返回还能继续到后继的节点 id 列表。 */
  const walk = (statement, incoming) => {
    const id = add('Statement', statement);
    incoming.forEach((from) => link(from, id, 'flow'));
    if (ts.isIfStatement(statement)) {
      const condition = add('Condition', statement.expression);
      link(id, condition, 'flow');
      const thenExit = walk(statement.thenStatement, [condition]);
      const elseExit = statement.elseStatement ? walk(statement.elseStatement, [condition]) : [condition];
      return [...thenExit, ...elseExit];
    }
    if (ts.isWhileStatement(statement) || ts.isDoStatement(statement)) {
      const condition = add('Condition', statement.expression);
      link(id, condition, 'flow');
      walk(statement.statement, [condition]).forEach((from) => link(from, condition, 'back'));
      return [condition];
    }
    if (ts.isForStatement(statement) || ts.isForOfStatement(statement) || ts.isForInStatement(statement)) {
      const condition = add('Condition', statement);
      link(id, condition, 'flow');
      walk(statement.statement, [condition]).forEach((from) => link(from, condition, 'back'));
      return [condition];
    }
    if (ts.isReturnStatement(statement) || ts.isThrowStatement(statement)) {
      link(id, exit, ts.isThrowStatement(statement) ? 'exception' : 'return');
      return [];
    }
    if (ts.isTryStatement(statement)) {
      const tried = walk(statement.tryBlock, [id]);
      if (!statement.catchClause) return tried;
      const handler = add('Catch', statement.catchClause);
      link(id, handler, 'exception');
      return [...tried, ...walk(statement.catchClause.block, [handler])];
    }
    if (ts.isBlock(statement)) {
      let current = [id];
      for (const child of statement.statements) {
        if (current.length === 0) return [];
        current = walk(child, current);
      }
      return current;
    }
    return [id];
  };

  const body = fn.body;
  const tail = ts.isBlock(body)
    ? body.statements.reduce((incoming, statement) => (incoming.length === 0 ? [] : walk(statement, incoming)), [entry])
    : walk(body, [entry]);
  tail.forEach((from) => link(from, exit, 'flow'));

  const variables = [];
  const seen = new Map();
  const visitIdentifiers = (candidate) => {
    if (ts.isIdentifier(candidate)) {
      const name = candidate.getText(sourceFile);
      let record = seen.get(name);
      if (!record) {
        record = { name, definitions: [], uses: [] };
        seen.set(name, record);
        variables.push(record);
      }
      const isDefinition = candidate.parent
        && (ts.isVariableDeclaration(candidate.parent) || ts.isParameter(candidate.parent))
        && candidate.parent.name === candidate;
      (isDefinition ? record.definitions : record.uses).push(rangeOf(sourceFile, candidate));
    }
    candidate.forEachChild(visitIdentifiers);
  };
  visitIdentifiers(fn);

  return { entry, exit, nodes, edges, variables };
}

function describeProject(ts, file) {
  const configPath = ts.findConfigFile(path.dirname(file), ts.sys.fileExists, 'tsconfig.json');
  if (!configPath) return { path: null, compilerOptions: null, files: [file], projectReferences: [] };
  const read = ts.readConfigFile(configPath, ts.sys.readFile);
  if (read.error) {
    return { path: configPath, compilerOptions: null, files: [file], projectReferences: [], error: ts.flattenDiagnosticMessageText(read.error.messageText, '\n') };
  }
  const parsed = ts.parseJsonConfigFileContent(read.config, ts.sys, path.dirname(configPath));
  return {
    path: configPath,
    compilerOptions: parsed.options,
    files: parsed.fileNames,
    projectReferences: (read.config.references || []).map((reference) => reference.path),
  };
}

/**
 * 编译选项优先用项目自己的 tsconfig; 没有 tsconfig 时用一套只关心语义的默认值。
 * strictNullChecks 必须打开, 否则 null/undefined 会被从联合类型里抹掉, 收窄就无从谈起。
 */
function compilerOptions(ts, file) {
  const configPath = ts.findConfigFile(path.dirname(file), ts.sys.fileExists, 'tsconfig.json');
  const defaults = {
    noEmit: true,
    allowJs: true,
    checkJs: false,
    skipLibCheck: true,
    strictNullChecks: true,
    target: ts.ScriptTarget.ESNext,
    module: ts.ModuleKind.ESNext,
    moduleResolution: ts.ModuleResolutionKind.Bundler,
    jsx: ts.JsxEmit.Preserve,
  };
  if (!configPath) return { options: defaults, configPath: null };
  const read = ts.readConfigFile(configPath, ts.sys.readFile);
  if (read.error) return { options: defaults, configPath };
  const parsed = ts.parseJsonConfigFileContent(read.config, ts.sys, path.dirname(configPath));
  return { options: { ...defaults, ...parsed.options, noEmit: true }, configPath };
}

function main() {
  const request = readRequest();
  const ts = loadTypeScript(request.compiler);
  const file = path.resolve(request.file);
  if (!fs.existsSync(file)) throw new Error(`no such file: ${file}`);

  if (request.kind === 'project') {
    process.stdout.write(JSON.stringify({ ok: true, result: describeProject(ts, file) }));
    return;
  }

  const program = ts.createProgram([file], compilerOptions(ts, file).options);
  const checker = program.getTypeChecker();
  const sourceFile = program.getSourceFile(file)
    || program.getSourceFiles().find((candidate) => path.resolve(candidate.fileName) === file);
  if (!sourceFile) throw new Error(`the compiler did not load ${file}`);
  const position = sourceFile.getPositionOfLineAndCharacter(request.line | 0, request.character | 0);

  let result = null;
  if (request.kind === 'type') result = analyzeType(ts, checker, sourceFile, position, request.depth | 0);
  else if (request.kind === 'narrowing') result = analyzeNarrowing(ts, checker, sourceFile, position);
  else if (request.kind === 'declarations') result = collectDeclarations(ts, sourceFile);
  else if (request.kind === 'references') result = findReferences(ts, program, checker, sourceFile, position);
  else if (request.kind === 'flow') result = buildFlow(ts, sourceFile, position);
  else throw new Error(`unknown kind: ${request.kind}`);
  process.stdout.write(JSON.stringify({ ok: true, result: result === undefined ? null : result }));
}

try {
  main();
} catch (error) {
  process.stdout.write(JSON.stringify({ ok: false, error: error && error.stack ? error.stack : String(error) }));
}
