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
  llm: {
    listProviders(): any[];
    listModels(provider: string, sessionId?: string): any[];
    resolveModelInfo(provider: string, model: string, sessionId?: string): any;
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
const commandHandlers: any = emptyObject();
const commandHandles: any = emptyObject();
const providedServices: any = emptyObject();
const toolGuards: any[] = [];
let toolGuardSubscription: any = null;
const settingsWatchers: any = emptyObject();
const settingsValues: any = emptyObject();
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

function addEventSubscription(event: string, listener: (...args: any[]) => any): () => void {
  if (!eventListeners[event]) {
    eventListeners[event] = [];
  }
  eventListeners[event].push(listener);
  if (eventHandles[event] === undefined) {
    const response = HostBridge.call("events.on", JSON.stringify({ event: event }));
    const parsed = JSON.parse(response);
    if (!parsed.ok) {
      eventListeners[event].pop();
      throw new Error(parsed.error || "event subscription failed");
    }
    eventHandles[event] = Number(parsed.handle);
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
    settingsValues[ns] = next;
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
    const documentListeners = eventListeners["settings/document-updated"] || [];
    for (let index = 0; index < documentListeners.length; index++) {
      documentListeners[index](ns, result.revision);
    }
    const updatedListeners = eventListeners["settings/updated"] || [];
    for (let index = 0; index < updatedListeners.length; index++) {
      updatedListeners[index](ns, next, previous, "update");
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

function createSettingsScope(ns: string, initial: any): any {
  settingsValues[ns] = initial;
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
    return createSettingsScope(ns, result.value);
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
    llm: {
      listProviders(): any[] {
        const response = HostBridge.call("llm.providers", "{}");
        const parsed = JSON.parse(response);
        if (!parsed.ok || !Array.isArray(parsed.providers)) {
          return [];
        }
        return parsed.providers;
      },
      listModels(provider: string, sessionId?: string): any[] {
        const response = HostBridge.call("llm.models", JSON.stringify({
          provider: provider,
          sessionId: sessionId,
        }));
        const parsed = JSON.parse(response);
        if (!parsed.ok || !Array.isArray(parsed.models)) {
          return [];
        }
        return parsed.models;
      },
      resolveModelInfo(provider: string, model: string, sessionId?: string): any {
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
      },
    },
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
        "settings", "agents", "sessions"];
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
    on(event: string, listener: (...args: any[]) => any, _options?: any): () => void {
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
        return addEventSubscription(event, scoped);
      }
      return addEventSubscription(event, listener);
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
  toolGuards.length = 0;
  toolGuardSubscription = null;
  sendResponse(id, true, {});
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
    try {
      const result = definition.execute(payload.arguments, { signal: null });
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
