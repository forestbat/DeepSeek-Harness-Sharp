import { HostBridge } from "dotnet:Dsh.Plugins.TypeScript.Contracts.HostBridge";

export interface PluginManifest {
  name: string;
  inject?: string[];
}

export interface ToolDefinition {
  name: string;
  description: string;
  parameters: any;
  outputSchema?: any;
  timeoutMs?: number;
  render?: (args: any, value: any) => any;
  isConcurrencySafe?: (args: any) => boolean;
  finalizeContent?: (exec: any, result: any) => any;
  presentCall?: (args: any) => any;
  presentResult?: (args: any, result: any) => any;
  execute(args: any, exec?: any): any;
}

export interface PluginContext {
  tools: {
    register(definition: ToolDefinition): () => void;
    get(name: string): any;
    getAll(): any[];
    guard(handler: (execution: any) => any): () => void;
    restrict(filter: any): () => void;
  };
  commands: {
    register(definition: any): () => void;
  };
  settings: any;
  agents: any;
  sessions: any;
  pluginCapabilities: any;
  credentials: any;
  storage: any;
  storageDomain: any;
  fs: any;
  subprocess: any;
  skills: any;
  compaction: any;
  webServer: any;
  llm: {
    listProviders(): any[];
    listModels(provider: string, sessionId?: string): any[];
    resolveModelInfo(provider: string, model: string, sessionId?: string): any;
    registerAdapter(providers: string[], adapter: any): any;
  };
  systemPrompt: {
    section(options: any): () => void;
    getSectionOrder(name: string): any;
  };
  logger: {
    debug(message: string): void;
    info(message: string): void;
    warn(message: string): void;
    error(message: string): void;
  };
  effect(execute: () => any, label?: string): () => void;
  get(name: string): any;
  provide(name: string, value?: any): () => void;
  inject(deps: string[], callback: (ctx: PluginContext) => any): () => void;
  on(event: string, listener: (...args: any[]) => any, options?: any): () => void;
  once(event: string, listener: (...args: any[]) => any, options?: any): () => void;
  emit(event: string, ...args: any[]): void;
  parallel(event: string, ...args: any[]): any;
  serial(event: string, ...args: any[]): any;
  bail(event: string, ...args: any[]): any;
  waterfall(event: string, ...args: any[]): any;
  isolate(name: string): PluginContext;
  plugin(plugin: any, config?: any): any;
}

let applyPlugin: any = null;
let configSchema: any = null;
let configSchemaInfo: any = null;
const disposers: Array<() => void> = [];
function emptyObject(): any {
  return JSON.parse("{}");
}

const toolHandlers: any = emptyObject();
const toolHandles: any = emptyObject();
const eventListeners: any = emptyObject();
const eventHandles: any = emptyObject();
const localOnlyEvents: any = emptyObject();
const commandHandlers: any = emptyObject();
const commandHandles: any = emptyObject();
const providedServices: any = emptyObject();
const toolGuards: any[] = [];
let toolGuardSubscription: any = null;
const toolAbortControllers: any = emptyObject();
const llmAdapters: any = emptyObject();
let nextLlmAdapter = 0;
const settingsWatchers: any = emptyObject();
const settingsValues: any = emptyObject();
const settingsRevisions: any = emptyObject();
const agentFacades: any = emptyObject();
const agentDisposers: any = emptyObject();
const sessionFacades: any = emptyObject();

function copyAnnotations(source: any, target: any): void {
  for (const key of ["description", "title", "default", "examples"]) {
    if (source && source[key] !== undefined) {
      target[key] = source[key];
    }
  }
}

function compileParameterProperties(spec: any): any {
  const properties = emptyObject();
  const required: string[] = [];
  const source = spec && typeof spec === "object" ? spec : {};
  const keys = Object.keys(source);
  for (let index = 0; index < keys.length; index++) {
    const key = keys[index];
    const value = source[key];
    properties[key] = compileValueSchema(value);
    if (value && value.required === true) {
      required.push(key);
    }
  }
  const result = emptyObject();
  result.properties = properties;
  if (required.length > 0) {
    result.required = required;
  }
  return result;
}

function compileValueSchema(spec: any): any {
  if (!spec || typeof spec !== "object") {
    return {};
  }
  if (Array.isArray(spec.oneOf)) {
    const out = emptyObject();
    const oneOf: any[] = [];
    for (let index = 0; index < spec.oneOf.length; index++) {
      oneOf.push(compileValueSchema(spec.oneOf[index]));
    }
    out.oneOf = oneOf;
    copyAnnotations(spec, out);
    return out;
  }
  const type = spec.type;
  if (type === "json") {
    return {};
  }
  const out = emptyObject();
  if (typeof type === "string") {
    out.type = type;
  }
  if (type === "array" && spec.items !== undefined) {
    out.items = compileValueSchema(spec.items);
  }
  if (type === "object") {
    out.additionalProperties = spec.additionalProperties === true;
    if (spec.properties && typeof spec.properties === "object") {
      out.properties = compileParameterProperties(spec.properties).properties;
    }
  }
  if (spec.enum !== undefined) {
    out.enum = spec.enum;
  }
  if (spec.const !== undefined) {
    out.const = spec.const;
  }
  copyAnnotations(spec, out);
  return out;
}

function normalizeParameters(parameters: any): any {
  if (parameters && typeof parameters === "object" && typeof parameters.type === "string") {
    return parameters;
  }
  const compiled = compileParameterProperties(parameters);
  const schema = emptyObject();
  schema.type = "object";
  schema.properties = compiled.properties;
  if (compiled.required) {
    schema.required = compiled.required;
  }
  return schema;
}

/** Compatibility with @deepseek-ai/dsh-tools defineTool. */
export function defineTool(options: any): any {
  const outputSchema = options && options.output && options.output.schema
    ? compileValueSchema(options.output.schema)
    : {};
  return {
    name: options.name,
    description: options.description,
    parameters: normalizeParameters(options.parameters),
    outputSchema: outputSchema,
    timeoutMs: options.timeoutMs,
    isConcurrencySafe: options.isConcurrencySafe,
    render: options && options.output ? options.output.render : undefined,
    presentationMeta: options && options.output ? options.output.presentationMeta : undefined,
    finalizeContent: options.finalizeContent,
    presentCall: options.presentCall,
    presentResult: options.presentResult,
    execute: options.execute,
  };
}

function errorMessage(error: any): string {
  if (error && typeof error.message === "string") {
    return error.message;
  }
  return String(error);
}

function serializeConfigSchema(schema: any): any {
  if (!schema || typeof schema !== "object" || !schema.state) {
    return null;
  }
  const state = schema.state;
  const out = emptyObject();
  out.kind = state.kind;
  if (state.descriptionValue !== undefined) {
    out.description = String(state.descriptionValue);
  }
  if (state.hasDefault) {
    out.hasDefault = true;
    out.defaultValue = state.defaultValue;
  }
  if (state.required === true) {
    out.required = true;
  }
  if (state.role !== undefined) {
    out.role = String(state.role);
  }
  if (state.kind === "array" && state.items) {
    const item = serializeConfigSchema(state.items);
    if (item) {
      out.items = item;
    }
  }
  if (state.kind === "object" && state.fields) {
    const fields = emptyObject();
    const keys = Object.keys(state.fields);
    for (let index = 0; index < keys.length; index++) {
      const child = serializeConfigSchema(state.fields[keys[index]]);
      if (child) {
        fields[keys[index]] = child;
      }
    }
    out.fields = fields;
  }
  return out;
}

function sendResponse(id: string, ok: boolean, result?: any, error?: string): void {
  HostBridge.send(JSON.stringify({
    id: id,
    ok: ok,
    result: ok ? result : undefined,
    error: ok ? undefined : (error ?? "unknown error"),
  }));
}

function releaseHostHandle(operation: string, handle: number): void {
  if (handle > 0) {
    HostBridge.call(operation, String(handle));
  }
}

function registerEffect(execute: () => any, _label?: string): () => void {
  const result = execute();
  if (typeof result === "function") {
    disposers.push(result);
    let active = true;
    return (): void => {
      if (!active) {
        return;
      }
      active = false;
      result();
    };
  }
  return (): void => {};
}

function addEventSubscription(event: string, listener: (...args: any[]) => any, options?: any): () => void {
  let settings: any = options;
  if (typeof settings === "boolean") {
    settings = { prepend: settings };
  }
  settings = settings && typeof settings === "object" ? settings : {};
  if (!eventListeners[event]) {
    eventListeners[event] = [];
  }
  if (settings.prepend === true) {
    eventListeners[event].unshift(listener);
  } else {
    eventListeners[event].push(listener);
  }
  if (eventHandles[event] === undefined && localOnlyEvents[event] !== true) {
    const payload: any = emptyObject();
    payload.event = event;
    payload.global = settings.global !== false;
    payload.prepend = settings.prepend === true;
    const response = HostBridge.call("events.on", JSON.stringify(payload));
    const parsed = JSON.parse(response);
    if (!parsed.ok) {
      const message = String(parsed.error || "event subscription failed");
      if (message.indexOf("event type is not available") >= 0) {
        localOnlyEvents[event] = true;
      } else {
        const listeners = eventListeners[event];
        const index = listeners.indexOf(listener);
        if (index >= 0) {
          listeners.splice(index, 1);
        }
        throw new Error(message);
      }
    } else {
      eventHandles[event] = Number(parsed.handle);
    }
  }
  let active = true;
  return (): void => {
    if (!active) {
      return;
    }
    active = false;
    const listeners = eventListeners[event];
    if (listeners) {
      const index = listeners.indexOf(listener);
      if (index >= 0) {
        listeners.splice(index, 1);
      }
      if (listeners.length === 0) {
        const handle = eventHandles[event];
        if (handle !== undefined) {
          delete eventHandles[event];
          releaseHostHandle("services.release", Number(handle));
        }
      }
    }
  };
}

function localEventListeners(event: string): any[] {
  const listeners = eventListeners[event];
  return listeners ? listeners.slice() : [];
}

function emitLocalEvent(event: string, args: any[]): void {
  const listeners = localEventListeners(event);
  for (let index = 0; index < listeners.length; index++) {
    try {
      listeners[index].apply(null, args);
    } catch (error) {
      HostBridge.log(3, "TypeScript event handler failed: " + errorMessage(error));
    }
  }
}

function runSerialEvent(event: string, args: any[], index: number): any {
  const listeners = localEventListeners(event);
  if (index >= listeners.length) {
    return Promise.resolve(undefined);
  }
  return Promise.resolve()
    .then(() => listeners[index].apply(null, args))
    .then((value: any) => {
      if (value !== undefined && value !== null && value !== false) {
        return value;
      }
      return runSerialEvent(event, args, index + 1);
    });
}

function runWaterfallEvent(event: string, args: any[], inner: any, index: number): any {
  const listeners = localEventListeners(event);
  let current = index;
  function next(): any {
    if (current >= listeners.length) {
      return typeof inner === "function" ? inner.apply(null, args) : undefined;
    }
    const listener = listeners[current++];
    return listener.apply(null, args.concat([next]));
  }
  return next();
}

function toolGuardListener(execution: any, next: any): any {
  for (let index = 0; index < toolGuards.length; index++) {
    const outcome = toolGuards[index](execution);
    if (outcome === undefined || outcome === null) {
      continue;
    }
    if (typeof outcome === "string") {
      return { kind: "deny", reason: outcome };
    }
    if (typeof outcome === "object" && outcome.kind === undefined && outcome.reason !== undefined) {
      return { kind: "deny", reason: String(outcome.reason) };
    }
    return outcome;
  }
  return next();
}

function hostCommand(operation: string, payload: any): any {
  const response = HostBridge.call(operation, JSON.stringify(payload || {}));
  const parsed = JSON.parse(response);
  if (parsed && parsed.ok === false) {
    const error: any = new Error(parsed.error || operation + " failed");
    if (parsed.code !== undefined) {
      error.code = String(parsed.code);
    }
    throw error;
  }
  return parsed;
}

function hostAsync(operation: string, payload: any): any {
  return Promise.resolve().then(() => hostCommand(operation, payload));
}

function addToolGuard(handler: any, scopeAgentId: string | null): any {
  const wrapped: any = scopeAgentId === null
    ? handler
    : (execution: any): any => {
      if (!agentMatchesId(execution ? execution.agent : null, scopeAgentId)) {
        return undefined;
      }
      return handler(execution);
    };
  toolGuards.push(wrapped);
  if (toolGuardSubscription === null) {
    toolGuardSubscription = addEventSubscription("tools/pre-execute", toolGuardListener);
  }
  let active = true;
  return (): void => {
    if (!active) {
      return;
    }
    active = false;
    const index = toolGuards.indexOf(wrapped);
    if (index >= 0) {
      toolGuards.splice(index, 1);
    }
    if (toolGuards.length === 0 && toolGuardSubscription !== null) {
      const dispose = toolGuardSubscription;
      toolGuardSubscription = null;
      dispose();
    }
  };
}

function agentMatchesId(agent: any, id: string): boolean {
  if (!agent || typeof agent !== "object") {
    return false;
  }
  return String(agent.id || "") === id || String(agent.agentId || "") === id;
}

function notifySetting(ns: string): void {
  try {
    const result = hostCommand("settings.get", { ns: ns });
    const next = result.value;
    const previous = settingsValues[ns];
    const nextJson = JSON.stringify(next);
    const previousJson = JSON.stringify(previous);
    const revision = result.revision;
    const previousRevision = settingsRevisions[ns];
    const valueChanged = nextJson !== previousJson;
    const revisionChanged = revision !== previousRevision;
    if (valueChanged || revisionChanged) {
      settingsValues[ns] = next;
      settingsRevisions[ns] = revision;
      if (valueChanged) {
        const watchers = settingsWatchers[ns];
        if (watchers) {
          for (let index = 0; index < watchers.length; index++) {
            try {
              watchers[index](next, previous);
            } catch (error) {
              HostBridge.log(3, "TypeScript settings watcher failed: " + errorMessage(error));
            }
          }
        }
        const updatedListeners = eventListeners["settings/updated"] || [];
        for (let index = 0; index < updatedListeners.length; index++) {
          updatedListeners[index](ns, next, previous, "update");
        }
      }
      const documentListeners = eventListeners["settings/document-updated"] || [];
      for (let index = 0; index < documentListeners.length; index++) {
        documentListeners[index](ns, revision);
      }
    }
  } catch (error) {
    HostBridge.log(3, "TypeScript settings refresh failed: " + errorMessage(error));
  }
}

function settingsWrite(operation: string, payload: any): any {
  return Promise.resolve().then(() => {
    hostCommand(operation, payload);
    notifySetting(payload.ns);
    return undefined;
  });
}

function createSettingsScope(ns: string, initial: any, revision: any): any {
  settingsValues[ns] = initial;
  settingsRevisions[ns] = revision;
  const scope: any = emptyObject();
  scope.get = (): any => hostCommand("settings.get", { ns: ns }).value;
  scope.watch = (callback: any): any => {
    if (!settingsWatchers[ns]) {
      settingsWatchers[ns] = [];
    }
    settingsWatchers[ns].push(callback);
    let active = true;
    return (): void => {
      if (!active) {
        return;
      }
      active = false;
      const list = settingsWatchers[ns];
      if (!list) {
        return;
      }
      const index = list.indexOf(callback);
      if (index >= 0) {
        list.splice(index, 1);
      }
    };
  };
  scope.update = (patch: any): any => settingsWrite("settings.update", { ns: ns, patch: patch });
  scope.replace = (section: any): any => settingsWrite("settings.replace", { ns: ns, section: section });
  return scope;
}

function createSettingsService(): any {
  const service: any = emptyObject();
  let status: any = { writable: true, hasDocument: true, documentPath: "" };
  try {
    status = hostCommand("settings.status", {});
  } catch (_) {
  }
  service.writable = status.writable === true;
  service.hasDocument = status.hasDocument === true;
  service.documentPath = status.documentPath;
  service.describe = (options?: any): any => {
    const payload: any = emptyObject();
    if (options && options.redactSecrets === true) {
      payload.redactSecrets = true;
    }
    const result = hostCommand("settings.describe", payload);
    service.writable = result.writable === true;
    service.hasDocument = result.hasDocument === true;
    if (result.documentPath !== undefined) {
      service.documentPath = result.documentPath;
    }
    return result.namespaces || [];
  };
  service.get = (ns: string): any => {
    try {
      return hostCommand("settings.get", { ns: ns }).value;
    } catch (_) {
      return undefined;
    }
  };
  service.register = (ns: string, schema: any, options?: any): any => {
    const payload: any = emptyObject();
    payload.ns = ns;
    payload.schema = serializeConfigSchema(schema) || {};
    if (options && options.base !== undefined) {
      payload.base = options.base;
    }
    if (options && options.applies !== undefined) {
      payload.applies = options.applies;
    }
    const result = hostCommand("settings.register", payload);
    return createSettingsScope(ns, result.value, result.revision);
  };
  service.installSection = (_owner: any, ns: string, schema: any, entry: any, hooks: any): any => {
    const scope = service.register(ns, schema, { base: entry });
    if (hooks) {
      if (typeof hooks.setSource === "function") {
        hooks.setSource(() => scope.get());
      }
      if (typeof hooks.onChange === "function") {
        hooks.onChange();
        scope.watch(() => hooks.onChange());
      }
    }
    return scope;
  };
  service.configure = (_options?: any, _owner?: any): any => (): void => {};
  service.update = (ns: string, patch: any, expectedRevision?: any): any => {
    const payload: any = emptyObject();
    payload.ns = ns;
    payload.patch = patch;
    if (expectedRevision !== undefined) {
      payload.expectedRevision = expectedRevision;
    }
    return settingsWrite("settings.update", payload);
  };
  service.replace = (ns: string, section: any, expectedRevision?: any): any => {
    const payload: any = emptyObject();
    payload.ns = ns;
    payload.section = section;
    if (expectedRevision !== undefined) {
      payload.expectedRevision = expectedRevision;
    }
    return settingsWrite("settings.replace", payload);
  };
  service.mutate = (ns: string, ops: any, expectedRevision?: any): any => {
    const payload: any = emptyObject();
    payload.ns = ns;
    payload.ops = ops;
    if (expectedRevision !== undefined) {
      payload.expectedRevision = expectedRevision;
    }
    return settingsWrite("settings.mutate", payload);
  };
  service.prepareDocument = (): any => Promise.resolve().then(() => hostCommand("settings.prepare", {}).path);
  return service;
}

function createSessionFacade(id: string): any {
  const session: any = emptyObject();
  session.id = id;
  let cachedSurface: any = undefined;
  session.eventAt = (seq: any): any => {
    const result = hostCommand("sessions.eventAt", { id: id, seq: seq });
    return result.event === null ? undefined : result.event;
  };
  session.snapshotEvents = (from?: any, to?: any): any => {
    const payload: any = emptyObject();
    payload.id = id;
    if (from !== undefined) {
      payload.from = from;
    }
    if (to !== undefined) {
      payload.to = to;
    }
    return hostCommand("sessions.snapshotEvents", payload).events || [];
  };
  session.ownEvents = (): any => hostCommand("sessions.ownEvents", { id: id }).events || [];
  session.append = (type: string, data: any, opts?: any): any => {
    const payload: any = emptyObject();
    payload.id = id;
    payload.type = type;
    payload.data = data;
    if (opts && typeof opts === "object") {
      if (opts.surfaceOp !== undefined) {
        payload.surfaceOp = opts.surfaceOp;
      }
      if (opts.sourceEventSeqs !== undefined) {
        payload.sourceEventSeqs = opts.sourceEventSeqs;
      }
    }
    return hostCommand("sessions.append", payload).event;
  };
  session.deriveMessages = (): any => hostCommand("sessions.deriveMessages", { id: id }).messages || [];
  Object.defineProperty(session, "events", {
    get: () => session.snapshotEvents(),
    enumerable: false,
    configurable: true,
  });
  Object.defineProperty(session, "cwd", {
    get: () => session.header ? session.header.cwd : session.workingDirectory,
    enumerable: false,
    configurable: true,
  });
  Object.defineProperty(session, "surface", {
    get: () => {
      if (cachedSurface === undefined) {
        try {
          const result = hostCommand("sessions.get", { id: id });
          if (result.session) {
            cachedSurface = result.session.surface;
          }
        } catch (_) {
        }
      }
      return cachedSurface;
    },
    set: (value: any) => {
      cachedSurface = value;
    },
    enumerable: true,
    configurable: true,
  });
  return session;
}

function syncSessionFacade(session: any, snapshot: any): void {
  if (!snapshot || typeof snapshot !== "object") {
    return;
  }
  session.id = String(snapshot.id || session.id || "");
  if (snapshot.header !== undefined) {
    session.header = snapshot.header;
  }
  if (snapshot.seq !== undefined) {
    session.seq = snapshot.seq;
  }
  if (snapshot.inheritedEventCount !== undefined) {
    session.inheritedEventCount = snapshot.inheritedEventCount;
  }
  if (snapshot.firstLiveSeq !== undefined) {
    session.firstLiveSeq = snapshot.firstLiveSeq;
  }
  if (snapshot.workingDirectory !== undefined) {
    session.workingDirectory = snapshot.workingDirectory;
  }
  if (snapshot.surface !== undefined) {
    session.surface = snapshot.surface;
  }
}

function makeSessionFacade(snapshot: any): any {
  const id = String(snapshot && snapshot.id ? snapshot.id : "");
  if (!id) {
    return snapshot;
  }
  let session = sessionFacades[id];
  if (!session) {
    session = createSessionFacade(id);
    sessionFacades[id] = session;
  }
  syncSessionFacade(session, snapshot);
  return session;
}

function createInboxFacade(agentId: string, initial: any): any {
  const inbox: any = emptyObject();
  let cached = initial || { nextTurn: [], nextStep: [], hasPending: false };
  function refresh(): any {
    try {
      const result = hostCommand("agents.get", { id: agentId });
      if (result.agent && result.agent.inbox) {
        cached = result.agent.inbox;
      }
    } catch (_) {
    }
    return cached;
  }
  Object.defineProperty(inbox, "nextTurn", {
    get: () => refresh().nextTurn || [],
    enumerable: true,
    configurable: true,
  });
  Object.defineProperty(inbox, "nextStep", {
    get: () => refresh().nextStep || [],
    enumerable: true,
    configurable: true,
  });
  Object.defineProperty(inbox, "hasPending", {
    get: () => refresh().hasPending === true,
    enumerable: true,
    configurable: true,
  });
  inbox.prepend = (target: string, message: any): any =>
    hostAsync("agents.inbox.prepend", { id: agentId, target: target, message: message });
  inbox.append = (target: string, message: any): any =>
    hostAsync("agents.inbox.append", { id: agentId, target: target, message: message });
  inbox.remove = (messageId: any): boolean => {
    const result = hostCommand("agents.inbox.remove", { id: agentId, messageId: String(messageId) });
    return result.removed === true;
  };
  inbox.clear = (): void => {
    hostCommand("agents.inbox.clear", { id: agentId });
  };
  return inbox;
}

function createAgentFacade(id: string): any {
  const agent: any = emptyObject();
  agent.id = id;
  agent.ctx = createContext(id);
  agent.session = makeSessionFacade({ id: id, header: { id: id } });
  agent.inbox = createInboxFacade(id, null);
  agent.followup = (message: any): void => {
    hostCommand("agents.followup", { id: id, message: message });
  };
  agent.steer = (message: any): void => {
    hostCommand("agents.steer", { id: id, message: message });
  };
  agent.inject = (message: any): void => {
    hostCommand("agents.inject", { id: id, message: message });
  };
  agent.send = (message: any, target: string, wakeup: boolean): void => {
    hostCommand("agents.send", { id: id, message: message, target: target, wakeup: wakeup });
  };
  agent.cancel = (cause: any, options?: any): void => {
    const payload: any = emptyObject();
    payload.id = id;
    if (cause !== undefined) {
      payload.cause = cause;
    }
    if (options && options.keepInbox === true) {
      payload.keepInbox = true;
    }
    hostCommand("agents.cancel", payload);
  };
  agent.whenIdle = (): any =>
    Promise.resolve().then(() => {
      hostCommand("agents.whenIdle", { id: id });
      return undefined;
    });
  agent.model = {
    current: (): any => {
      if (!agent.options) {
        return undefined;
      }
      return {
        provider: agent.options.provider,
        model: agent.options.model,
        reasoningEffort: agent.options.reasoningEffort,
        maxTokens: agent.options.maxTokens,
      };
    },
  };
  return agent;
}

function makeAgentFacade(snapshot: any): any {
  const id = String(snapshot && snapshot.id ? snapshot.id : "");
  if (!id) {
    return snapshot;
  }
  let agent = agentFacades[id];
  if (!agent) {
    agent = createAgentFacade(id);
    agentFacades[id] = agent;
  }
  agent.id = id;
  if (snapshot.agentId !== undefined) {
    agent.agentId = snapshot.agentId;
  }
  if (snapshot.status !== undefined) {
    agent.status = snapshot.status;
  }
  if (snapshot.options !== undefined) {
    agent.options = snapshot.options;
  }
  if (snapshot.session !== undefined) {
    agent.session = makeSessionFacade(snapshot.session);
  }
  return agent;
}

function isAgentSnapshot(value: any): boolean {
  return Boolean(value && typeof value === "object" && typeof value.id === "string"
    && typeof value.agentId === "string" && value.session !== undefined);
}

function isSessionSnapshot(value: any): boolean {
  return Boolean(value && typeof value === "object" && typeof value.id === "string"
    && value.header && typeof value.header === "object" && value.header.id === value.id);
}

function hydrateEventValue(value: any): any {
  if (Array.isArray(value)) {
    const array: any[] = [];
    for (let index = 0; index < value.length; index++) {
      array.push(hydrateEventValue(value[index]));
    }
    return array;
  }
  if (value === null || typeof value !== "object") {
    return value;
  }
  if (isAgentSnapshot(value)) {
    return makeAgentFacade(value);
  }
  if (isSessionSnapshot(value)) {
    return makeSessionFacade(value);
  }
  const copy: any = emptyObject();
  const keys = Object.keys(value);
  for (let index = 0; index < keys.length; index++) {
    copy[keys[index]] = hydrateEventValue(value[keys[index]]);
  }
  return copy;
}

function hydrateEventArgs(args: any): any[] {
  const hydrated: any[] = [];
  if (!Array.isArray(args)) {
    return hydrated;
  }
  for (let index = 0; index < args.length; index++) {
    hydrated.push(hydrateEventValue(args[index]));
  }
  return hydrated;
}

function createAgentsService(): any {
  const service: any = emptyObject();
  service.get = (id: any): any => {
    const result = hostCommand("agents.get", { id: String(id) });
    return result.agent ? makeAgentFacade(result.agent) : undefined;
  };
  service.list = (): any[] => {
    const result = hostCommand("agents.list", {});
    const agents = result.agents || [];
    const output: any[] = [];
    for (let index = 0; index < agents.length; index++) {
      output.push(makeAgentFacade(agents[index]));
    }
    return output;
  };
  service.roots = (): any[] => {
    const result = hostCommand("agents.roots", {});
    const agents = result.agents || [];
    const output: any[] = [];
    for (let index = 0; index < agents.length; index++) {
      output.push(makeAgentFacade(agents[index]));
    }
    return output;
  };
  service.isOwnedBy = (id: any, owner: any): boolean => {
    if (!owner) {
      return false;
    }
    const agent = service.get(id);
    return Boolean(agent && owner && String(agent.agentId || "") === String(owner.agentId || ""));
  };
  service.currentInitiator = (): any => undefined;
  service.withInitiator = (_agent: any, operation: any): any => operation();
  service.withoutInitiator = (operation: any): any => operation();
  service.create = (options?: any): any =>
    Promise.resolve().then(() => {
      const result = hostCommand("agents.create", options || {});
      const agent = makeAgentFacade(result.agent);
      const handle = Number(result.handle || 0);
      return {
        agent: agent,
        dispose: (): any => Promise.resolve().then(() => {
          if (handle > 0) {
            hostCommand("host.release", { handle: handle });
          }
          return undefined;
        }),
      };
    });
  service.resume = (options?: any): any =>
    Promise.resolve().then(() => {
      const result = hostCommand("agents.resume", options || {});
      const agent = makeAgentFacade(result.agent);
      const handle = Number(result.handle || 0);
      return {
        agent: agent,
        dispose: (): any => Promise.resolve().then(() => {
          if (handle > 0) {
            hostCommand("host.release", { handle: handle });
          }
          return undefined;
        }),
      };
    });
  return service;
}

function createSessionsService(): any {
  const service: any = emptyObject();
  service.get = (id: any): any => {
    const result = hostCommand("sessions.get", { id: String(id) });
    return result.session ? makeSessionFacade(result.session) : undefined;
  };
  service.list = (): any[] => {
    const result = hostCommand("sessions.list", {});
    const sessions = result.sessions || [];
    const output: any[] = [];
    for (let index = 0; index < sessions.length; index++) {
      output.push(makeSessionFacade(sessions[index]));
    }
    return output;
  };
  service.flush = (session: any): any => {
    const id = typeof session === "string" ? session : session && session.id ? String(session.id) : "";
    return Promise.resolve().then(() => {
      const result = hostCommand("sessions.flush", { id: id });
      return result.participated === true;
    });
  };
  service.create = (options?: any): any => {
    const result = hostCommand("sessions.create", options || {});
    return makeSessionFacade(result.session);
  };
  service.fork = (source: any, boundary?: any, childSessionId?: any): any => {
    const payload: any = emptyObject();
    payload.id = typeof source === "string" ? source : String(source && source.id ? source.id : "");
    if (boundary !== undefined) {
      payload.boundary = boundary;
    }
    if (childSessionId !== undefined) {
      payload.childId = childSessionId;
    }
    const result = hostCommand("sessions.fork", payload);
    return makeSessionFacade(result.session);
  };
  return service;
}

function createCapabilitiesService(): any {
  const service: any = emptyObject();
  service.call = (operation: string, args?: any): any => hostCommand(operation, args || {});
  service.readFile = (args: any): any => hostCommand("files.read", args || {});
  service.writeFile = (args: any): any => hostCommand("files.write", args || {});
  service.sendHttp = (args: any): any => hostCommand("http.send", args || {});
  return service;
}

function createCredentialsService(): any {
  const service: any = emptyObject();
  service.resolve = (ref: any): any =>
    hostAsync("credentials.resolve", { ref: String(ref) }).then((result: any) => result.resolved);
  service.describe = (ref: any): any =>
    hostAsync("credentials.describe", { ref: String(ref) });
  service.set = (ref: any, value: any): any =>
    hostAsync("credentials.set", { ref: String(ref), value: String(value) }).then(() => undefined);
  service.unset = (ref: any): any =>
    hostAsync("credentials.unset", { ref: String(ref) }).then(() => undefined);
  service.readRecord = (key: any): any =>
    hostAsync("credentials.readRecord", { key: String(key) }).then((result: any) => result.record || undefined);
  service.describeRecord = (key: any): any =>
    hostAsync("credentials.describeRecord", { key: String(key) });
  service.listRecords = (): any =>
    hostAsync("credentials.listRecords", {}).then((result: any) => result.records || []);
  service.writeRecord = (key: any, record: any): any =>
    hostAsync("credentials.writeRecord", { key: String(key), record: record }).then(() => undefined);
  service.deleteRecord = (key: any): any =>
    hostAsync("credentials.deleteRecord", { key: String(key) }).then(() => undefined);
  service.modifyRecord = (key: any, transform: any): any =>
    service.readRecord(key).then((record: any) => {
      const next = transform(record);
      if (next === undefined) {
        return service.deleteRecord(key).then(() => undefined);
      }
      return service.writeRecord(key, next).then(() => next);
    });
  return service;
}

function makeStorageTable(handle: number, tableName: string, initial: any): any {
  const records: any = emptyObject();
  const initialKeys = initial && typeof initial === "object" ? Object.keys(initial) : [];
  for (let index = 0; index < initialKeys.length; index++) {
    records[initialKeys[index]] = initial[initialKeys[index]];
  }
  const table: any = emptyObject();
  table.get = (key: any): any => records[String(key)];
  table.entries = (): any[] => {
    const result: any[] = [];
    const keys = Object.keys(records);
    for (let index = 0; index < keys.length; index++) {
      result.push([keys[index], records[keys[index]]]);
    }
    return result;
  };
  table.keys = (): string[] => Object.keys(records);
  Object.defineProperty(table, "size", {
    get: () => Object.keys(records).length,
    enumerable: true,
    configurable: true,
  });
  table.put = (key: any, value: any): any =>
    hostAsync("storage.put", { handle: handle, table: tableName, key: String(key), value: value }).then(() => {
      records[String(key)] = value;
      return undefined;
    });
  table.delete = (key: any): any =>
    hostAsync("storage.delete", { handle: handle, table: tableName, key: String(key) }).then((result: any) => {
      if (result.removed === true) {
        delete records[String(key)];
      }
      return result.removed === true;
    });
  table.update = (key: any, transform: any): any => {
    const current = records[String(key)];
    if (current === undefined) {
      return Promise.reject(new Error("missing-key"));
    }
    const next = transform(current);
    return table.put(key, next).then(() => next);
  };
  return table;
}

function createStorageDomainService(): any {
  const domainService: any = emptyObject();
  domainService.open = (spec: any): any => {
    const payload: any = emptyObject();
    payload.name = String(spec && spec.name ? spec.name : "");
    payload.tables = spec && spec.tables ? Object.keys(spec.tables) : [];
    if (spec && spec.global !== undefined) {
      payload.globalInitial = spec.global ? spec.global.initial : undefined;
    }
    return hostAsync("storage.open", payload).then((opened: any) => {
      const handle = Number(opened.handle || 0);
      const tables: any = emptyObject();
      const initialTables = opened.tables || {};
      const names = Object.keys(initialTables);
      for (let index = 0; index < names.length; index++) {
        tables[names[index]] = makeStorageTable(handle, names[index], initialTables[names[index]]);
      }
      const domain: any = emptyObject();
      domain.name = payload.name;
      domain.table = (name: string): any => {
        if (!tables[name]) {
          throw new Error("domain '" + payload.name + "' declares no table '" + name + "'");
        }
        return tables[name];
      };
      domain.close = (): any => Promise.resolve().then(() => {
        releaseHostHandle("host.release", handle);
        return undefined;
      });
      if (spec && spec.global !== undefined) {
        let current = opened.global;
        const globalHandle: any = emptyObject();
        globalHandle.get = (): any => current;
        globalHandle.set = (value: any): any =>
          hostAsync("storage.setGlobal", { handle: handle, value: value }).then(() => {
            current = value;
            return undefined;
          });
        domain.global = globalHandle;
      }
      return domain;
    });
  };
  return domainService;
}

function createStorageService(domainService: any): any {
  const service: any = emptyObject();
  service.domain = domainService;
  service.form = (name: string): any => name === "domain" ? domainService : undefined;
  return service;
}

function createFsService(): any {
  const service: any = emptyObject();
  service.resolve = (path: any, opts?: any): any => {
    const payload: any = emptyObject();
    payload.path = String(path);
    if (opts !== undefined) {
      payload.opts = opts;
    }
    return hostAsync("fs.resolve", payload).then((result: any) => result.target);
  };
  service.stat = (target: any): any =>
    hostAsync("fs.stat", { target: target }).then((result: any) => result.info === null ? undefined : result.info);
  service.lstat = (path: any, opts?: any): any => {
    const payload: any = emptyObject();
    payload.path = String(path);
    if (opts !== undefined) {
      payload.opts = opts;
    }
    return hostAsync("fs.lstat", payload).then((result: any) => result.info === null ? undefined : result.info);
  };
  service.readText = (target: any): any =>
    hostAsync("fs.readText", { target: target }).then((result: any) => String(result.text));
  service.writeText = (target: any, content: any, expected?: any): any => {
    const payload: any = emptyObject();
    payload.target = target;
    payload.content = String(content);
    if (expected !== undefined) {
      payload.expected = expected;
    }
    return hostAsync("fs.writeText", payload).then((result: any) => result.outcome);
  };
  service.editText = (target: any, edit: any, expected?: any): any => {
    const payload: any = emptyObject();
    payload.target = target;
    payload.edit = edit;
    if (expected !== undefined) {
      payload.expected = expected;
    }
    return hostAsync("fs.editText", payload).then((result: any) => result.outcome);
  };
  service.listDir = (target: any): any =>
    hostAsync("fs.listDir", { target: target }).then((result: any) => result.entries || []);
  service.fileUrl = (target: any): any =>
    hostAsync("fs.fileUrl", { target: target }).then((result: any) => String(result.url));
  service.processPath = (target: any): any =>
    hostAsync("fs.processPath", { target: target }).then((result: any) => String(result.path));
  service.contains = (parent: any, child: any): any =>
    hostAsync("fs.contains", { parent: parent, child: child }).then((result: any) => result.contains === true);
  return service;
}

function createSubprocessService(): any {
  const service: any = emptyObject();
  service.resolveExecutable = (command: any, env?: any, _signal?: any): any => {
    const payload: any = emptyObject();
    payload.command = String(command);
    if (env !== undefined) {
      payload.env = env;
    }
    return hostAsync("subprocess.resolveExecutable", payload).then((result: any) => String(result.path));
  };
  service.spawn = (spec: any): any => {
    const payload: any = emptyObject();
    payload.argv = spec && spec.argv ? spec.argv : [];
    if (spec && spec.cwd !== undefined) {
      payload.cwd = spec.cwd;
    }
    if (spec && spec.env !== undefined) {
      payload.env = spec.env;
    }
    if (spec && spec.stdio !== undefined) {
      payload.stdio = spec.stdio;
    }
    const opened = hostCommand("subprocess.spawn", payload);
    const handle = Number(opened.handle || 0);
    const subprocess: any = emptyObject();
    subprocess.pid = Number(opened.pid || 0);
    const makeReader = (streamName: string): any => {
      const reader: any = emptyObject();
      reader.readFrom = (from?: any): any => {
        const request: any = emptyObject();
        request.handle = handle;
        request.stream = streamName;
        request.from = from === undefined ? 0 : from;
        return hostCommand("subprocess.read", request).read;
      };
      return reader;
    };
    subprocess.collected = { stdout: makeReader("stdout"), stderr: makeReader("stderr") };
    let donePromise: any = null;
    Object.defineProperty(subprocess, "done", {
      get: () => {
        if (donePromise === null) {
          donePromise = Promise.resolve().then(() => hostCommand("subprocess.wait", { handle: handle }).outcome);
        }
        return donePromise;
      },
      enumerable: true,
      configurable: true,
    });
    subprocess.waitForExit = (): any => subprocess.done;
    subprocess.terminate = (): void => {
      hostCommand("subprocess.terminate", { handle: handle });
    };
    subprocess.write = (text: any): any =>
      hostAsync("subprocess.write", { handle: handle, text: String(text) });
    subprocess.dispose = (): any => Promise.resolve().then(() => {
      releaseHostHandle("host.release", handle);
      return undefined;
    });
    return subprocess;
  };
  return service;
}

function skillSummaryFromCandidate(candidate: any, providerName: string): any {
  const summary: any = emptyObject();
  summary.name = String(candidate.name);
  summary.description = String(candidate.description || "");
  summary.whenToUse = candidate.whenToUse;
  summary.invocation = candidate.invocation || { modelInvocable: true, userInvocable: true };
  summary.source = candidate.source !== undefined ? candidate.source : providerName;
  summary.provider = candidate.provider !== undefined ? candidate.provider : providerName;
  if (candidate.resourceBase !== undefined) {
    summary.resourceBase = candidate.resourceBase;
  }
  return summary;
}

function createSkillsService(): any {
  const service: any = emptyObject();
  const localProviders: any[] = [];
  const localCandidates: any = emptyObject();
  service.registerProvider = (factory: any): any => {
    const control: any = emptyObject();
    control.signal = null;
    control.invalidate = (): void => {};
    const provider: any = factory(control);
    if (!provider || typeof provider.name !== "string") {
      throw new Error("skills.registerProvider requires a provider with a name");
    }
    localProviders.push(provider);
    let active = true;
    return (): void => {
      if (!active) {
        return;
      }
      active = false;
      const index = localProviders.indexOf(provider);
      if (index >= 0) {
        localProviders.splice(index, 1);
      }
    };
  };
  function listLocal(options: any, index: number, output: any[]): any {
    if (index >= localProviders.length) {
      return Promise.resolve(output);
    }
    const provider = localProviders[index];
    if (!provider || typeof provider.list !== "function") {
      return listLocal(options, index + 1, output);
    }
    return Promise.resolve()
      .then(() => provider.list(options || {}))
      .then((observation: any) => {
        const candidates = observation && observation.candidates ? observation.candidates : [];
        for (let candidateIndex = 0; candidateIndex < candidates.length; candidateIndex++) {
          const candidate = candidates[candidateIndex];
          if (!candidate || !candidate.name) {
            continue;
          }
          localCandidates[provider.name + ":" + String(candidate.name)] = candidate;
          output.push(skillSummaryFromCandidate(candidate, provider.name));
        }
        return listLocal(options, index + 1, output);
      });
  }
  function getLocal(name: string, options: any, index: number): any {
    if (index >= localProviders.length) {
      return Promise.resolve(undefined);
    }
    const provider = localProviders[index];
    if (!provider || typeof provider.list !== "function") {
      return getLocal(name, options, index + 1);
    }
    return Promise.resolve()
      .then(() => provider.list(options || {}))
      .then((observation: any) => {
        const candidates = observation && observation.candidates ? observation.candidates : [];
        let candidate: any = null;
        for (let candidateIndex = 0; candidateIndex < candidates.length; candidateIndex++) {
          if (candidates[candidateIndex] && String(candidates[candidateIndex].name) === name) {
            candidate = candidates[candidateIndex];
          }
        }
        if (!candidate || typeof provider.get !== "function") {
          return getLocal(name, options, index + 1);
        }
        return Promise.resolve(provider.get(candidate, options || {})).then((skill: any) =>
          skill !== undefined && skill !== null ? skill : getLocal(name, options, index + 1));
      });
  }
  service.list = (options?: any): any => {
    const payload: any = emptyObject();
    if (options && options.cwd !== undefined) {
      payload.cwd = options.cwd;
    }
    return hostAsync("skills.list", payload).then((result: any) => {
      const base = result.skills || [];
      return listLocal(options || {}, 0, base.slice());
    });
  };
  service.listNames = (): any => service.list().then((rows: any[]) => {
    const names: string[] = [];
    for (let index = 0; index < rows.length; index++) {
      names.push(String(rows[index].name));
    }
    return names;
  });
  service.get = (name: any, options?: any): any => {
    const payload: any = emptyObject();
    payload.name = String(name);
    if (options && options.cwd !== undefined) {
      payload.cwd = options.cwd;
    }
    return hostAsync("skills.get", payload).then((result: any) => {
      if (result.skill) {
        return result.skill;
      }
      return getLocal(String(name), options || {}, 0);
    });
  };
  service.register = (registration: any): any => {
    const payload: any = emptyObject();
    payload.name = registration?.name;
    payload.description = registration?.description;
    payload.content = registration?.content;
    if (registration?.whenToUse !== undefined) {
      payload.whenToUse = registration.whenToUse;
    }
    if (registration?.source !== undefined) {
      payload.source = registration.source;
    }
    if (registration?.provider !== undefined) {
      payload.provider = registration.provider;
    }
    if (registration?.path !== undefined) {
      payload.path = registration.path;
    }
    if (registration?.invocation !== undefined) {
      payload.invocation = registration.invocation;
    }
    if (registration?.resourceBase !== undefined) {
      payload.resourceBase = registration.resourceBase;
    }
    const result = hostCommand("skills.register", payload);
    const handle = Number(result.handle || 0);
    let active = true;
    return (): void => {
      if (!active) {
        return;
      }
      active = false;
      releaseHostHandle("services.release", handle);
    };
  };
  return service;
}

function agentIdOf(agent: any): string {
  if (typeof agent === "string") {
    return agent;
  }
  return String(agent && agent.id ? agent.id : "");
}

function createCompactionService(): any {
  const service: any = emptyObject();
  service.compactIfNeeded = (agent: any, trigger: any): any => {
    const payload: any = emptyObject();
    payload.agent = agentIdOf(agent);
    payload.trigger = typeof trigger === "string" ? trigger : (trigger && trigger.kind ? String(trigger.kind) : "pressure");
    return hostAsync("compaction.compactIfNeeded", payload).then((result: any) => result.result);
  };
  service.compactNow = (agent: any, _signal?: any, sourceCommandId?: any): any => {
    const payload: any = emptyObject();
    payload.agent = agentIdOf(agent);
    if (sourceCommandId !== undefined) {
      payload.sourceCommandId = String(sourceCommandId);
    }
    return hostAsync("compaction.compactNow", payload).then((result: any) => result.result);
  };
  service.compactInTurn = (agent: any, focus?: any): any => {
    const payload: any = emptyObject();
    payload.agent = agentIdOf(agent);
    if (focus !== undefined) {
      payload.focus = String(focus);
    }
    return hostAsync("compaction.compactInTurn", payload).then((result: any) => result.result);
  };
  service.compactRegion = (start: any, end: any, agent: any): any => {
    const payload: any = emptyObject();
    payload.start = Number(start);
    payload.end = Number(end);
    payload.agent = agentIdOf(agent);
    return hostAsync("compaction.compactRegion", payload).then((result: any) => result.result);
  };
  return service;
}

function createWebServerService(): any {
  const service: any = emptyObject();
  let info: any = { host: "127.0.0.1", port: 0 };
  try {
    info = hostCommand("webServer.info", {});
  } catch (_) {
  }
  service.host = info.host;
  service.port = Number(info.port || 0);
  service.register = (route: any): any => {
    const payload: any = emptyObject();
    payload.route = { kind: route && route.kind ? String(route.kind) : "exact", path: route && route.path ? String(route.path) : "" };
    const result = hostCommand("webServer.register", payload);
    const handle = Number(result.handle || 0);
    if (result.host !== undefined) {
      service.host = result.host;
    }
    if (result.port !== undefined) {
      service.port = Number(result.port);
    }
    let active = true;
    return (): void => {
      if (!active) {
        return;
      }
      active = false;
      releaseHostHandle("host.release", handle);
    };
  };
  return service;
}

function createLlmService(): any {
  const service: any = emptyObject();
  const findLocalAdapter = (provider: string): any => {
    const ids = Object.keys(llmAdapters);
    for (let index = 0; index < ids.length; index++) {
      const entry = llmAdapters[ids[index]];
      const providers = entry && entry.providers ? entry.providers : [];
      for (let providerIndex = 0; providerIndex < providers.length; providerIndex++) {
        if (String(providers[providerIndex]) === provider) {
          return entry;
        }
      }
    }
    return null;
  };
  service.listProviders = (): any[] => {
    const response = HostBridge.call("llm.providers", "{}");
    const parsed = JSON.parse(response);
    const providers: any[] = parsed.ok && Array.isArray(parsed.providers) ? parsed.providers.slice() : [];
    const ids = Object.keys(llmAdapters);
    for (let index = 0; index < ids.length; index++) {
      const entry = llmAdapters[ids[index]];
      const names = entry && entry.providers ? entry.providers : [];
      for (let providerIndex = 0; providerIndex < names.length; providerIndex++) {
        let exists = false;
        for (let existingIndex = 0; existingIndex < providers.length; existingIndex++) {
          if (String(providers[existingIndex].id) === String(names[providerIndex])) {
            exists = true;
          }
        }
        if (!exists) {
          providers.push({
            id: String(names[providerIndex]),
            name: String(names[providerIndex]),
          });
        }
      }
    }
    return providers;
  };
  service.listModels = (provider: string, sessionId?: string): any[] => {
    const local = findLocalAdapter(provider);
    if (local && typeof local.adapter.listModels === "function") {
      const models = local.adapter.listModels(provider);
      return Array.isArray(models) ? models : [];
    }
    const response = HostBridge.call("llm.models", JSON.stringify({
      provider: provider,
      sessionId: sessionId,
    }));
    const parsed = JSON.parse(response);
    if (!parsed.ok || !Array.isArray(parsed.models)) {
      return [];
    }
    return parsed.models;
  };
  service.resolveModelInfo = (provider: string, model: string, sessionId?: string): any => {
    const local = findLocalAdapter(provider);
    if (local && typeof local.adapter.resolveModel === "function") {
      return local.adapter.resolveModel(provider, model);
    }
    const response = HostBridge.call("llm.resolve", JSON.stringify({
      provider: provider,
      model: model,
      sessionId: sessionId,
    }));
    const parsed = JSON.parse(response);
    if (!parsed.ok) {
      return undefined;
    }
    return parsed.info;
  };
  service.registerAdapter = (providers: any, adapter: any): any => {
    if (!Array.isArray(providers) || providers.length === 0) {
      throw new Error("llm.registerAdapter requires a non-empty provider list");
    }
    if (!adapter) {
      throw new Error("llm.registerAdapter requires an adapter");
    }
    const adapterId = "adapter-" + String(nextLlmAdapter++);
    let providerInfo: any = undefined;
    if (typeof adapter.providerInfo === "function") {
      try {
        providerInfo = adapter.providerInfo(String(providers[0]));
      } catch (_) {
      }
    }
    llmAdapters[adapterId] = { adapter: adapter, providers: providers.slice() };
    const payload: any = emptyObject();
    payload.providers = providers;
    payload.adapterId = adapterId;
    if (providerInfo !== undefined) {
      payload.providerInfo = providerInfo;
    }
    const response = HostBridge.call("llm.registerAdapter", JSON.stringify(payload));
    const parsed = JSON.parse(response);
    if (!parsed.ok) {
      delete llmAdapters[adapterId];
      throw new Error(parsed.error || "llm.registerAdapter failed");
    }
    const handle = Number(parsed.handle || 0);
    let active = true;
    return (): void => {
      if (!active) {
        return;
      }
      active = false;
      delete llmAdapters[adapterId];
      releaseHostHandle("services.release", handle);
    };
  };
  return service;
}

function eventMatchesScope(eventName: string, args: any[], scopeId: string): boolean {
  if (eventName.indexOf("agent/") === 0 && args.length > 0 && args[0]) {
    return agentMatchesId(args[0].agent, scopeId);
  }
  if (eventName.indexOf("session/") === 0 && args.length > 0 && args[0]) {
    return String(args[0].id || "") === scopeId;
  }
  if (eventName.indexOf("tools/") === 0 && args.length > 0) {
    return agentMatchesId(args[0] ? args[0].agent : null, scopeId);
  }
  return true;
}

function runAgentDisposers(agentId: string): void {
  const list = agentDisposers[agentId];
  if (!list) {
    return;
  }
  delete agentDisposers[agentId];
  for (let index = list.length - 1; index >= 0; index--) {
    try {
      list[index]();
    } catch (_) {
    }
  }
}

function createContext(scopeAgentId?: string | null): PluginContext {
  const scopeId = scopeAgentId === undefined || scopeAgentId === null ? null : String(scopeAgentId);
  const storageDomain = createStorageDomainService();
  const context: any = {
    tools: {
      register(definition: ToolDefinition): () => void {
        const payload: any = emptyObject();
        payload.name = definition.name;
        payload.description = definition.description;
        payload.parameters = definition.parameters;
        payload.outputSchema = definition.outputSchema;
        payload.timeoutMs = definition.timeoutMs;
        payload.hasRender = typeof definition.render === "function";
        payload.hasPresentation = typeof (definition as any).presentationMeta === "function"
          || typeof definition.presentResult === "function"
          || typeof definition.presentCall === "function";
        payload.hasIsConcurrencySafe = typeof definition.isConcurrencySafe === "function";
        payload.hasFinalizeContent = typeof definition.finalizeContent === "function";
        if (scopeId !== null) {
          payload.agentId = scopeId;
        }
        const registered = HostBridge.registerTool(JSON.stringify(payload));
        const parsed = JSON.parse(registered);
        if (!parsed.ok) {
          throw new Error(parsed.error || "tool registration failed");
        }
        toolHandlers[definition.name] = definition;
        toolHandles[definition.name] = Number(parsed.handle);
        let active = true;
        return (): void => {
          if (!active) {
            return;
          }
          active = false;
          delete toolHandlers[definition.name];
          const handle: number | undefined = toolHandles[definition.name];
          if (handle !== undefined) {
            delete toolHandles[definition.name];
            HostBridge.unregisterTool(handle);
          }
        };
      },
      get(name: string): any {
        if (scopeId !== null) {
          const scoped = hostCommand("agents.tools.get", { id: scopeId, name: name });
          return scoped.tool === null || scoped.tool === undefined ? undefined : scoped.tool;
        }
        const response = HostBridge.call("tools.get", JSON.stringify({ name: name }));
        const parsed = JSON.parse(response);
        if (!parsed.ok) {
          return undefined;
        }
        return parsed.tool;
      },
      getAll(): any[] {
        if (scopeId !== null) {
          const scoped = hostCommand("agents.tools.list", { id: scopeId });
          return scoped.tools || [];
        }
        const response = HostBridge.call("tools.list", "{}");
        const parsed = JSON.parse(response);
        if (!parsed.ok || !Array.isArray(parsed.tools)) {
          return [];
        }
        return parsed.tools;
      },
      guard(handler: (execution: any) => any): () => void {
        return addToolGuard(handler, scopeId);
      },
      restrict(filter: any): () => void {
        if (scopeId === null) {
          throw new Error("tools.restrict() requires an agent-scoped context (agent.ctx)");
        }
        const payload: any = emptyObject();
        payload.id = scopeId;
        if (filter && filter.allow !== undefined) {
          payload.allow = filter.allow;
        }
        if (filter && filter.deny !== undefined) {
          payload.deny = filter.deny;
        }
        const result = hostCommand("agents.tools.restrict", payload);
        const handle = Number(result.handle || 0);
        let active = true;
        return (): void => {
          if (!active) {
            return;
          }
          active = false;
          if (handle > 0) {
            hostCommand("host.release", { handle: handle });
          }
        };
      },
    },
    commands: {
      register(definition: any): () => void {
        const response = HostBridge.call("commands.register", JSON.stringify({
          name: definition?.name,
          description: definition?.description,
          input: definition?.input,
          recordInput: definition?.recordInput,
          acceptsPrompt: definition?.acceptsPrompt === true,
        }));
        const parsed = JSON.parse(response);
        if (!parsed.ok) {
          throw new Error(parsed.error || "command registration failed");
        }
        const name = String(definition?.name ?? "");
        commandHandlers[name] = definition;
        commandHandles[name] = Number(parsed.handle);
        let active = true;
        return (): void => {
          if (!active) {
            return;
          }
          active = false;
          delete commandHandlers[name];
          const handle: number | undefined = commandHandles[name];
          if (handle !== undefined) {
            delete commandHandles[name];
            releaseHostHandle("services.release", handle);
          }
        };
      },
    },
    settings: createSettingsService(),
    agents: createAgentsService(),
    sessions: createSessionsService(),
    pluginCapabilities: createCapabilitiesService(),
    credentials: createCredentialsService(),
    storage: createStorageService(storageDomain),
    storageDomain: storageDomain,
    fs: createFsService(),
    subprocess: createSubprocessService(),
    skills: createSkillsService(),
    compaction: createCompactionService(),
    webServer: createWebServerService(),
    llm: createLlmService(),
    systemPrompt: {
      section(options: any): () => void {
        const response = HostBridge.call("systemPrompt.section", JSON.stringify({
          name: options?.name,
          text: options?.text,
          complete: options?.complete === true,
          after: options?.after,
          before: options?.before,
        }));
        const parsed = JSON.parse(response);
        if (!parsed.ok) {
          throw new Error(parsed.error || "systemPrompt.section failed");
        }
        const handle = Number(parsed.handle);
        let active = true;
        return (): void => {
          if (!active) {
            return;
          }
          active = false;
          releaseHostHandle("services.release", handle);
        };
      },
      getSectionOrder(_name: string): any {
        return undefined;
      },
    },
    logger: {
      debug(message: string): void { HostBridge.log(0, message); },
      info(message: string): void { HostBridge.log(1, message); },
      warn(message: string): void { HostBridge.log(2, message); },
      error(message: string): void { HostBridge.log(3, message); },
    },
    effect(execute: () => any, label?: string): () => void {
      const dispose = registerEffect(execute, label);
      if (scopeId !== null) {
        if (!agentDisposers[scopeId]) {
          agentDisposers[scopeId] = [];
        }
        agentDisposers[scopeId].push(dispose);
      }
      return dispose;
    },
    get(name: string): any {
      if (providedServices[name] !== undefined) {
        return providedServices[name];
      }
      if (context[name] !== undefined) {
        return context[name];
      }
      return undefined;
    },
    provide(name: string, value?: any): () => void {
      providedServices[name] = value === undefined ? true : value;
      let active = true;
      return (): void => {
        if (!active) {
          return;
        }
        active = false;
        delete providedServices[name];
      };
    },
    inject(deps: string[], callback: (scoped: PluginContext) => any): () => void {
      const available = ["tools", "commands", "llm", "systemPrompt", "logger", "pluginCapabilities",
        "settings", "agents", "sessions", "credentials", "storage", "storageDomain", "fs",
        "subprocess", "skills", "compaction", "webServer"];
      for (let index = 0; index < deps.length; index++) {
        if (available.indexOf(deps[index]) < 0) {
          return (): void => {};
        }
      }
      try {
        return registerEffect(() => callback(createContext(scopeId)));
      } catch (error) {
        HostBridge.log(3, "TypeScript ctx.inject failed: " + errorMessage(error));
        return (): void => {};
      }
    },
    on(event: string, listener: (...args: any[]) => any, options?: any): () => void {
      if (scopeId !== null) {
        const scoped: any = (...args: any[]): any => {
          if (!eventMatchesScope(event, args, scopeId)) {
            const next = args.length > 0 && typeof args[args.length - 1] === "function"
              ? args[args.length - 1]
              : null;
            return next ? next() : undefined;
          }
          return listener.apply(null, args);
        };
        return addEventSubscription(event, scoped, options);
      }
      return addEventSubscription(event, listener, options);
    },
    once(event: string, listener: (...args: any[]) => any, options?: any): () => void {
      let dispose: any = null;
      let active = true;
      const wrapper: any = (...args: any[]): any => {
        if (active) {
          active = false;
          if (dispose) {
            dispose();
          }
          return listener.apply(null, args);
        }
        return undefined;
      };
      dispose = context.on(event, wrapper, options);
      return dispose;
    },
    emit(event: string, ...args: any[]): void {
      emitLocalEvent(event, args);
    },
    parallel(event: string, ...args: any[]): any {
      const listeners = localEventListeners(event);
      const tasks: any[] = [];
      for (let index = 0; index < listeners.length; index++) {
        tasks.push(Promise.resolve().then(() => listeners[index].apply(null, args)));
      }
      return Promise.all(tasks).then(() => undefined);
    },
    serial(event: string, ...args: any[]): any {
      return runSerialEvent(event, args, 0);
    },
    bail(event: string, ...args: any[]): any {
      const listeners = localEventListeners(event);
      for (let index = 0; index < listeners.length; index++) {
        const value = listeners[index].apply(null, args);
        if (value !== undefined && value !== null && value !== false) {
          return value;
        }
      }
      return undefined;
    },
    waterfall(event: string, ...args: any[]): any {
      const callArgs = args.slice();
      const inner = callArgs.length > 0 ? callArgs.pop() : undefined;
      return runWaterfallEvent(event, callArgs, inner, 0);
    },
    isolate(name: string): PluginContext {
      const child: any = createContext(scopeId);
      const isolated: any = emptyObject();
      const parentGet = child.get;
      const parentProvide = child.provide;
      child.provide = (serviceName: string, value?: any): () => void => {
        if (serviceName === name) {
          isolated[name] = value === undefined ? true : value;
          let active = true;
          return (): void => {
            if (!active) {
              return;
            }
            active = false;
            delete isolated[name];
          };
        }
        return parentProvide(serviceName, value);
      };
      child.get = (serviceName: string): any => {
        if (isolated[serviceName] !== undefined) {
          return isolated[serviceName];
        }
        return parentGet(serviceName);
      };
      return child;
    },
    plugin(plugin: any, config?: any): any {
      const child = createContext(scopeId);
      const apply = typeof plugin === "function"
        ? plugin
        : plugin && typeof plugin.apply === "function"
          ? plugin.apply
          : null;
      if (!apply) {
        throw new Error("invalid plugin: expected a function or an object with apply");
      }
      let active = true;
      let cleanup: any = null;
      const fiber: any = emptyObject();
      fiber.dispose = (): void => {
        if (!active) {
          return;
        }
        active = false;
        if (typeof cleanup === "function") {
          cleanup();
        } else if (cleanup && typeof cleanup.dispose === "function") {
          cleanup.dispose();
        }
      };
      const result = apply(child, config || {});
      if (result && typeof result.then === "function") {
        result.then((value: any) => {
          cleanup = value;
        }, (error: any) => {
          HostBridge.log(3, "TypeScript nested plugin failed: " + errorMessage(error));
        });
      } else {
        cleanup = result;
      }
      disposers.push(() => fiber.dispose());
      return fiber;
    },
  };
  return context;
}

function finishApply(id: string, result: any): void {
  const resultPayload: any = JSON.parse("{}");
  if (configSchemaInfo !== null) {
    resultPayload.schema = configSchemaInfo;
  }
  if (result && typeof result.then === "function") {
    result.then((value: any) => {
      if (typeof value === "function") {
        disposers.push(value);
      }
      sendResponse(id, true, resultPayload);
    }, (error: any) => sendResponse(id, false, undefined, errorMessage(error)));
    return;
  }
  if (typeof result === "function") {
    disposers.push(result);
  }
  sendResponse(id, true, resultPayload);
}

function stopPlugin(id: string): void {
  for (let index = disposers.length - 1; index >= 0; index--) {
    try {
      disposers[index]();
    } catch (_) {
    }
  }
  disposers.length = 0;
  for (const name in toolHandlers) {
    delete toolHandlers[name];
  }
  for (const name in toolHandles) {
    delete toolHandles[name];
  }
  for (const event in eventHandles) {
    releaseHostHandle("services.release", Number(eventHandles[event]));
    delete eventHandles[event];
  }
  for (const event in eventListeners) {
    delete eventListeners[event];
  }
  for (const event in localOnlyEvents) {
    delete localOnlyEvents[event];
  }
  for (const name in commandHandles) {
    releaseHostHandle("services.release", Number(commandHandles[name]));
    delete commandHandles[name];
  }
  for (const name in commandHandlers) {
    delete commandHandlers[name];
  }
  for (const id in agentDisposers) {
    runAgentDisposers(id);
  }
  for (const name in agentFacades) {
    delete agentFacades[name];
  }
  for (const name in sessionFacades) {
    delete sessionFacades[name];
  }
  for (const name in settingsWatchers) {
    delete settingsWatchers[name];
  }
  for (const name in settingsValues) {
    delete settingsValues[name];
  }
  for (const name in settingsRevisions) {
    delete settingsRevisions[name];
  }
  for (const name in toolAbortControllers) {
    delete toolAbortControllers[name];
  }
  for (const name in llmAdapters) {
    delete llmAdapters[name];
  }
  toolGuards.length = 0;
  toolGuardSubscription = null;
  sendResponse(id, true, {});
}

function sendMaybeResult(id: string, result: any): void {
  if (result && typeof result.then === "function") {
    result.then((value: any) => sendResponse(id, true, value),
      (error: any) => sendResponse(id, false, undefined, errorMessage(error)));
    return;
  }
  sendResponse(id, true, result);
}

function createAbortController(): any {
  let aborted = false;
  let reason: any = undefined;
  const listeners: any[] = [];
  const signal: any = emptyObject();
  Object.defineProperty(signal, "aborted", {
    get: () => aborted,
    enumerable: true,
    configurable: true,
  });
  Object.defineProperty(signal, "reason", {
    get: () => reason,
    enumerable: true,
    configurable: true,
  });
  signal.onabort = null;
  signal.addEventListener = (type: string, callback: any): void => {
    if (type === "abort" && typeof callback === "function") {
      listeners.push(callback);
    }
  };
  signal.removeEventListener = (type: string, callback: any): void => {
    if (type !== "abort") {
      return;
    }
    const index = listeners.indexOf(callback);
    if (index >= 0) {
      listeners.splice(index, 1);
    }
  };
  signal.throwIfAborted = (): void => {
    if (aborted) {
      throw reason !== undefined ? reason : new Error("aborted");
    }
  };
  const controller: any = emptyObject();
  controller.signal = signal;
  controller.abort = (value?: any): void => {
    if (aborted) {
      return;
    }
    aborted = true;
    reason = value !== undefined ? value : new Error("aborted");
    const event: any = { type: "abort", target: signal };
    if (typeof signal.onabort === "function") {
      try {
        signal.onabort(event);
      } catch (_) {
      }
    }
    const snapshot = listeners.slice();
    for (let index = 0; index < snapshot.length; index++) {
      try {
        snapshot[index](event);
      } catch (_) {
      }
    }
  };
  return controller;
}

function drainAdapterChunks(iterator: any, chunks: any[]): any {
  return Promise.resolve().then(() => iterator.next()).then((step: any) => {
    if (!step || step.done) {
      return chunks;
    }
    chunks.push(step.value);
    return drainAdapterChunks(iterator, chunks);
  });
}

function collectAdapterChunks(result: any): any {
  return Promise.resolve().then(() => {
    if (result === undefined || result === null) {
      return [];
    }
    if (Array.isArray(result)) {
      return result;
    }
    if (typeof result.then === "function") {
      return result.then(collectAdapterChunks);
    }
    if (typeof result.next === "function") {
      return drainAdapterChunks(result, []);
    }
    return [];
  });
}

function dispatchWaterfall(id: string, payload: any): void {
  const listeners = eventListeners[payload.event] || [];
  if (listeners.length === 0) {
    sendResponse(id, true, null);
    return;
  }
  const args = hydrateEventArgs(payload.args || []);
  let index = 0;
  let hostNextCalled = false;
  let hostNextValue: any = undefined;
  function next(): any {
    if (index >= listeners.length) {
      if (!hostNextCalled) {
        const response = HostBridge.call("events.next", JSON.stringify({ id: id }));
        const parsed = JSON.parse(response);
        if (!parsed.ok) {
          throw new Error(parsed.error || "event next failed");
        }
        hostNextValue = parsed.value;
        hostNextCalled = true;
      }
      return hostNextValue;
    }
    const listener = listeners[index++];
    const callArgs: any[] = [];
    for (let argIndex = 0; argIndex < args.length; argIndex++) {
      callArgs.push(args[argIndex]);
    }
    callArgs.push(next);
    return listener.apply(null, callArgs);
  }
  try {
    const result = next();
    if (result && typeof result.then === "function") {
      result.then((value: any) => sendResponse(id, true, value),
        (error: any) => sendResponse(id, false, undefined, errorMessage(error)));
    } else {
      sendResponse(id, true, result);
    }
  } catch (error) {
    sendResponse(id, false, undefined, errorMessage(error));
  }
}

function dispatch(requestJson: string): string {
  const request = JSON.parse(requestJson);
  const id: string = request.id;
  const payload = JSON.parse(request.payload || "null");
  if (request.op === "start") {
    if (applyPlugin === null) {
      sendResponse(id, false, undefined, "plugin has no apply function");
      return "";
    }
    try {
      let config = payload || {};
      if (configSchema && configSchema["~standard"] && typeof configSchema["~standard"].validate === "function") {
        const validated = configSchema["~standard"].validate(config);
        if (validated.issues && validated.issues.length > 0) {
          sendResponse(id, false, undefined, "invalid plugin config: " + JSON.stringify(validated.issues));
          return "";
        }
        config = validated.value === undefined ? {} : validated.value;
      }
      const result = applyPlugin(createContext(), config);
      finishApply(id, result);
    } catch (error) {
      sendResponse(id, false, undefined, errorMessage(error));
    }
    return "";
  }
  if (request.op === "stop") {
    stopPlugin(id);
    return "";
  }
  if (request.op === "tool.execute") {
    const definition: ToolDefinition | undefined = toolHandlers[payload.name];
    if (!definition) {
      sendResponse(id, false, undefined, "unknown tool: " + payload.name);
      return "";
    }
    const callId = String(payload.callId || "");
    const controller = createAbortController();
    if (callId !== "") {
      toolAbortControllers[callId] = controller;
    }
    const exec: any = emptyObject();
    if (payload.execution) {
      if (payload.execution.rootCallId !== undefined) {
        exec["rootCallId"] = payload.execution.rootCallId;
      }
      exec["callId"] = payload.execution.callId;
      exec["agent"] = hydrateEventValue(payload.execution.agent);
      exec["session"] = hydrateEventValue(payload.execution.session);
    }
    exec["signal"] = controller.signal;
    exec["name"] = payload.name;
    try {
      const result = definition.execute(payload.arguments, exec);
      if (result && typeof result.then === "function") {
        result.then((value: any) => {
          if (callId !== "") {
            delete toolAbortControllers[callId];
          }
          sendResponse(id, true, value);
        }, (error: any) => {
          if (callId !== "") {
            delete toolAbortControllers[callId];
          }
          sendResponse(id, false, undefined, errorMessage(error));
        });
      } else {
        if (callId !== "") {
          delete toolAbortControllers[callId];
        }
        sendResponse(id, true, result);
      }
    } catch (error) {
      if (callId !== "") {
        delete toolAbortControllers[callId];
      }
      sendResponse(id, false, undefined, errorMessage(error));
    }
    return "";
  }
  if (request.op === "tool.cancel") {
    const callId = String(payload.callId || "");
    const controller = toolAbortControllers[callId];
    if (controller) {
      controller.abort(new Error(String(payload.reason || "tool aborted")));
    }
    sendResponse(id, true, { ok: true });
    return "";
  }
  if (request.op === "tool.presentationMeta") {
    const definition: any = toolHandlers[payload.name];
    if (!definition) {
      sendResponse(id, true, undefined);
      return "";
    }
    try {
      let result: any = undefined;
      if (typeof definition.presentationMeta === "function") {
        result = definition.presentationMeta(payload.arguments, payload.value);
      } else if (typeof definition.presentResult === "function") {
        result = definition.presentResult(payload.arguments, {
          value: payload.value,
          isError: false,
          content: [],
        });
        if (result && typeof result.then === "function") {
          result = result.then((value: any) => value === undefined && typeof definition.presentCall === "function"
            ? definition.presentCall(payload.arguments)
            : value);
        } else if (result === undefined && typeof definition.presentCall === "function") {
          result = definition.presentCall(payload.arguments);
        }
      } else if (typeof definition.presentCall === "function") {
        result = definition.presentCall(payload.arguments);
      }
      sendMaybeResult(id, result);
    } catch (error) {
      sendResponse(id, false, undefined, errorMessage(error));
    }
    return "";
  }
  if (request.op === "tool.isConcurrencySafe") {
    const definition: any = toolHandlers[payload.name];
    if (!definition || typeof definition.isConcurrencySafe !== "function") {
      sendResponse(id, true, false);
      return "";
    }
    try {
      sendMaybeResult(id, definition.isConcurrencySafe(payload.arguments));
    } catch (error) {
      sendResponse(id, false, undefined, errorMessage(error));
    }
    return "";
  }
  if (request.op === "tool.finalize") {
    const definition: any = toolHandlers[payload.name];
    if (!definition || typeof definition.finalizeContent !== "function") {
      sendResponse(id, true, undefined);
      return "";
    }
    try {
      const execution = hydrateEventValue(payload.execution || {});
      const result = hydrateEventValue(payload.result || {});
      sendMaybeResult(id, definition.finalizeContent(execution, result));
    } catch (error) {
      sendResponse(id, false, undefined, errorMessage(error));
    }
    return "";
  }
  if (request.op === "settings.changed") {
    notifySetting(String(payload.ns || ""));
    sendResponse(id, true, { ok: true });
    return "";
  }
  if (request.op === "llm.adapter.listModels") {
    const entry: any = llmAdapters[payload.adapterId];
    const adapter: any = entry && entry.adapter ? entry.adapter : entry;
    if (!adapter || typeof adapter.listModels !== "function") {
      sendResponse(id, true, []);
      return "";
    }
    try {
      sendMaybeResult(id, adapter.listModels(payload.provider));
    } catch (error) {
      sendResponse(id, false, undefined, errorMessage(error));
    }
    return "";
  }
  if (request.op === "llm.adapter.resolveModel") {
    const entry: any = llmAdapters[payload.adapterId];
    const adapter: any = entry && entry.adapter ? entry.adapter : entry;
    if (!adapter || typeof adapter.resolveModel !== "function") {
      const fallback: any = emptyObject();
      fallback.provider = payload.provider;
      fallback.id = payload.model;
      fallback.name = payload.model;
      sendResponse(id, true, fallback);
      return "";
    }
    try {
      sendMaybeResult(id, adapter.resolveModel(payload.provider, payload.model));
    } catch (error) {
      sendResponse(id, false, undefined, errorMessage(error));
    }
    return "";
  }
  if (request.op === "llm.adapter.stream") {
    const entry: any = llmAdapters[payload.adapterId];
    const adapter: any = entry && entry.adapter ? entry.adapter : entry;
    if (!adapter || typeof adapter.stream !== "function") {
      sendResponse(id, false, undefined, "llm adapter stream is unavailable");
      return "";
    }
    const options: any = emptyObject();
    const keys = ["provider", "model", "reasoningEffort", "messages", "system", "tools",
      "temperature", "maxTokens", "stop", "sessionId", "purpose"];
    for (let index = 0; index < keys.length; index++) {
      if (payload[keys[index]] !== undefined) {
        options[keys[index]] = payload[keys[index]];
      }
    }
    try {
      collectAdapterChunks(adapter.stream(options)).then((chunks: any) => sendResponse(id, true, chunks),
        (error: any) => sendResponse(id, false, undefined, errorMessage(error)));
    } catch (error) {
      sendResponse(id, false, undefined, errorMessage(error));
    }
    return "";
  }
  if (request.op === "command.execute") {
    const definition = commandHandlers[payload.name];
    if (!definition || typeof definition.handler !== "function") {
      sendResponse(id, false, undefined, "unknown command: " + payload.name);
      return "";
    }
    try {
      const result = definition.handler(payload.invocation || {});
      if (result && typeof result.then === "function") {
        result.then((value: any) => sendResponse(id, true, value),
          (error: any) => sendResponse(id, false, undefined, errorMessage(error)));
      } else {
        sendResponse(id, true, result);
      }
    } catch (error) {
      sendResponse(id, false, undefined, errorMessage(error));
    }
    return "";
  }
  if (request.op === "event") {
    const eventName = payload.event;
    const listeners = eventListeners[eventName] || [];
    const args = hydrateEventArgs(payload.args || []);
    for (let index = 0; index < listeners.length; index++) {
      try {
        listeners[index].apply(null, args);
      } catch (error) {
        HostBridge.log(3, "TypeScript event handler failed: " + errorMessage(error));
      }
    }
    if (eventName === "agent/disposed") {
      const disposed = args.length > 0 && args[0] ? args[0].agent : null;
      if (disposed && disposed.id) {
        runAgentDisposers(String(disposed.id));
      }
    }
    return "";
  }
  if (request.op === "event.waterfall") {
    dispatchWaterfall(id, payload);
    return "";
  }
  if (request.op === "tool.render") {
    const definition = toolHandlers[payload.name];
    if (!definition || typeof definition.render !== "function") {
      return "";
    }
    try {
      const rendered = definition.render(payload.arguments, payload.value);
      return rendered === undefined || rendered === null ? "" : JSON.stringify(rendered);
    } catch (error) {
      HostBridge.log(3, "TypeScript tool render failed: " + errorMessage(error));
      return "";
    }
  }
  sendResponse(id, false, undefined, "unsupported operation: " + request.op);
  return "";
}

export function definePlugin(manifest: PluginManifest, setup: (ctx: PluginContext, config: any) => any, schema?: any): any {
  applyPlugin = setup;
  configSchema = schema ?? null;
  configSchemaInfo = serializeConfigSchema(configSchema);
  HostBridge.initialize(dispatch);
  return {
    name: manifest.name,
    inject: manifest.inject ?? [],
    apply: setup,
  };
}
