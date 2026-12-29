import { definePlugin } from "../../../sdk/typescript/dsh-plugin.ts";
import { defineTool } from "../../../sdk/typescript/compat/dsh-tools.ts";

export default definePlugin({
  name: "test/typescript-minimal",
  inject: [],
}, (ctx, config) => {
  const prefix = config && config.prefix ? String(config.prefix) : "echo";
  let eventCount = 0;
  let lastSessionEvent = "none";
  let lastPreStep = "none";
  let lastRequest = "none";
  ctx.on("tools/change", () => {
    eventCount++;
  });
  ctx.on("session/event", (session: any, event: any) => {
    lastSessionEvent = String(session && session.id ? session.id : "")
      + "|" + String(event && event.type ? event.type : "")
      + "|" + String(event && event.seq !== undefined && event.seq !== null ? event.seq : "")
      + "|" + String(event && event.data && event.data.turn !== undefined ? event.data.turn : "");
  });
  ctx.tools.guard((exec: any) => {
    if (exec && exec.name === "ts_echo" && exec.arguments && exec.arguments.text === "guarded") {
      return "guarded by ts";
    }
    return undefined;
  });
  ctx.on("tools/pre-execute", (exec: any, next: any) => {
    if (exec && exec.name === "ts_echo" && exec.arguments && exec.arguments.text === "blocked") {
      return { kind: "deny", reason: "blocked by ts" };
    }
    return next();
  });
  ctx.on("tools/post-execute", (exec: any, result: any, next: any) => {
    if (exec && exec.name === "ts_echo" && exec.arguments && exec.arguments.text === "post") {
      const value = result && result.value ? result.value : {};
      const text = value.text !== undefined ? String(value.text) : "missing";
      next();
      return {
        kind: "accept",
        content: [{ type: "text", text: "post:" + text }],
        additionalContexts: [{
          id: "ctx-note",
          role: "user",
          content: [{ type: "text", text: "context-note" }],
          source: { kind: "user" },
        }],
      };
    }
    return next();
  });
  ctx.on("agent/pre-step", (payload: any, next: any) => {
    const decision = next();
    const kind = decision && decision.kind ? String(decision.kind) : "none";
    const messages = payload && payload.messages ? payload.messages : [];
    lastPreStep = String(messages.length) + ":" + kind;
    return decision;
  });
  ctx.on("agent/request", (payload: any, next: any) => {
    const decision = next();
    const provider = decision && decision.provider ? String(decision.provider) : "";
    const model = decision && decision.model ? String(decision.model) : "";
    lastRequest = provider + "/" + model;
    return {
      provider: "ts-provider",
      model: "ts-model",
      reasoningEffort: decision ? decision.reasoningEffort : undefined,
      temperature: decision ? decision.temperature : undefined,
      maxTokens: decision ? decision.maxTokens : undefined,
      stop: decision ? decision.stop : undefined,
    };
  });
  ctx.effect(() => ctx.systemPrompt.section({
    name: "test:typescript-minimal",
    text: "TypeScript plugin prompt: " + prefix,
  }), "typescript-minimal prompt");
  ctx.tools.register(defineTool({
    name: "ts_echo",
    description: "Echo text through a compiled TypeScript plugin",
    parameters: {
      text: { type: "string", required: true },
    },
    output: {
      schema: {
        type: "object",
        additionalProperties: false,
        properties: {
          text: { type: "string" },
          count: { type: "number" },
          events: { type: "number" },
        },
      },
      render: (_args: any, value: any) => [{ type: "text", text: value.text }],
    },
    execute: (args: any) => {
      return { text: prefix + ":" + args.text, count: args.text.length, events: eventCount };
    },
  }));
  ctx.commands.register({
    name: "ts-echo",
    description: "Echo text through a compiled TypeScript plugin command",
    input: { hint: "<text>" },
    handler: (invocation: any) => {
      const tools = ctx.get("tools");
      const existing = tools && typeof tools.get === "function" ? tools.get("ts_echo") : undefined;
      const all = tools && typeof tools.getAll === "function" ? tools.getAll() : [];
      const state = existing && all.length > 0 ? "ok" : "missing";
      return {
        kind: existing ? "success" : "error",
        text: prefix + ":" + String(invocation && invocation.rawInput ? invocation.rawInput : "") + ":" + state,
      };
    },
  });
  ctx.commands.register({
    name: "ts-event",
    description: "Return the last session event observed by the TypeScript plugin",
    handler: () => ({ kind: "success", text: lastSessionEvent }),
  });
  ctx.commands.register({
    name: "ts-prestep",
    description: "Return the last pre-step decision observed by the TypeScript plugin",
    handler: () => ({ kind: "success", text: lastPreStep }),
  });
  ctx.commands.register({
    name: "ts-llm",
    description: "Check that the llm service facade is exposed to the TypeScript plugin",
    handler: () => {
      const llm = ctx.get("llm");
      const ok = llm && typeof llm.listProviders === "function" && Array.isArray(llm.listProviders());
      return { kind: ok ? "success" : "error", text: ok ? "ok" : "missing" };
    },
  });
  ctx.commands.register({
    name: "ts-request",
    description: "Return the last agent request model observed by the TypeScript plugin",
    handler: () => ({ kind: "success", text: lastRequest }),
  });
});
