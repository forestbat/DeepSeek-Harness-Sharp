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
const disposers: Array<() => void> = [];
function emptyObject(): any {
  return JSON.parse("{}");
}

const toolHandlers: any = emptyObject();
const toolHandles: any = emptyObject();
const eventListeners: any = emptyObject();
const eventHandles: any = emptyObject();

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

function createContext(): PluginContext {
  return {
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
    get(_name: string): any {
      return undefined;
    },
    provide(_name: string, _value?: any): () => void {
      return (): void => {};
    },
    inject(deps: string[], callback: (scoped: PluginContext) => any): () => void {
      const available = ["tools", "systemPrompt", "logger", "pluginCapabilities"];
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
    },
  };
}

function finishApply(id: string, result: any): void {
  if (result && typeof result.then === "function") {
    result.then((value: any) => {
      if (typeof value === "function") {
        disposers.push(value);
      }
      sendResponse(id, true, {});
    }, (error: any) => sendResponse(id, false, undefined, errorMessage(error)));
    return;
  }
  if (typeof result === "function") {
    disposers.push(result);
  }
  sendResponse(id, true, {});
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
  sendResponse(id, true, {});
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
  HostBridge.initialize(dispatch);
  return {
    name: manifest.name,
    inject: manifest.inject ?? [],
    apply: setup,
  };
}
