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
  };
  commands: {
    register(definition: any): () => void;
  };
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
let currentContext: any = null;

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

function createContext(): PluginContext {
  const context: any = {
    tools: {
      register(definition: ToolDefinition): () => void {
        const registered = HostBridge.registerTool(JSON.stringify({
          name: definition.name,
          description: definition.description,
          parameters: definition.parameters,
          outputSchema: definition.outputSchema,
          timeoutMs: definition.timeoutMs,
          hasRender: typeof definition.render === "function",
        }));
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
        const response = HostBridge.call("tools.get", JSON.stringify({ name: name }));
        const parsed = JSON.parse(response);
        if (!parsed.ok) {
          return undefined;
        }
        return parsed.tool;
      },
      getAll(): any[] {
        const response = HostBridge.call("tools.list", "{}");
        const parsed = JSON.parse(response);
        if (!parsed.ok || !Array.isArray(parsed.tools)) {
          return [];
        }
        return parsed.tools;
      },
      guard(handler: (execution: any) => any): () => void {
        toolGuards.push(handler);
        if (toolGuardSubscription === null) {
          toolGuardSubscription = addEventSubscription("tools/pre-execute", toolGuardListener);
        }
        let active = true;
        return (): void => {
          if (!active) {
            return;
          }
          active = false;
          const index = toolGuards.indexOf(handler);
          if (index >= 0) {
            toolGuards.splice(index, 1);
          }
          if (toolGuards.length === 0 && toolGuardSubscription !== null) {
            const dispose = toolGuardSubscription;
            toolGuardSubscription = null;
            dispose();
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
    effect: registerEffect,
    get(name: string): any {
      if (providedServices[name] !== undefined) {
        return providedServices[name];
      }
      if (currentContext !== null && currentContext[name] !== undefined) {
        return currentContext[name];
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
      const available = ["tools", "commands", "llm", "systemPrompt", "logger", "pluginCapabilities"];
      for (let index = 0; index < deps.length; index++) {
        if (available.indexOf(deps[index]) < 0) {
          return (): void => {};
        }
      }
      try {
        return registerEffect(() => callback(createContext()));
      } catch (error) {
        HostBridge.log(3, "TypeScript ctx.inject failed: " + errorMessage(error));
        return (): void => {};
      }
    },
    on(event: string, listener: (...args: any[]) => any, _options?: any): () => void {
      return addEventSubscription(event, listener);
    },
  };
  currentContext = context;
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
  const args = payload.args || [];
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
    const listeners = eventListeners[payload.event] || [];
    const args = payload.args || [];
    for (let index = 0; index < listeners.length; index++) {
      try {
        listeners[index].apply(null, args);
      } catch (error) {
        HostBridge.log(3, "TypeScript event handler failed: " + errorMessage(error));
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
