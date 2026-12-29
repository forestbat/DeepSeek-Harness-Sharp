import { definePlugin } from "../../../sdk/typescript/dsh-plugin.ts";
import { defineTool } from "../../../sdk/typescript/compat/dsh-tools.ts";
import { createUserMessage } from "../../../sdk/typescript/compat/dsh-llm.ts";
import Schema from "../../../sdk/typescript/compat/schemastery.ts";

export default definePlugin({
  name: "test/typescript-minimal",
  inject: [],
}, (ctx, config) => {
  const prefix = config && config.prefix ? String(config.prefix) : "echo";
  let eventCount = 0;
  let lastSessionEvent = "none";
  let lastPreStep = "none";
  let lastRequest = "none";
  let lastAgentCreated = "none";
  let scopedRestriction: any = null;
  let scopedGuard: any = null;
  let scopedTool: any = null;
  let createdAgent: any = null;
  ctx.on("tools/change", () => {
    eventCount++;
  });
  ctx.on("agent/created", (payload: any) => {
    const agent = payload && payload.agent ? payload.agent : null;
    lastAgentCreated = agent
      ? String(agent.id) + ":" + (agent.ctx && agent.ctx.tools ? "ctx" : "noctx")
      : "missing";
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
  ctx.commands.register({
    name: "ts-agent-created",
    description: "Return the last agent/created payload observed by the TypeScript plugin",
    handler: () => ({ kind: "success", text: lastAgentCreated }),
  });
  ctx.commands.register({
    name: "ts-scope",
    description: "Inspect and restrict tools through an agent-scoped context",
    input: { hint: "<agent-id>" },
    handler: (invocation: any) => {
      const id = String(invocation && invocation.rawInput ? invocation.rawInput : "").trim();
      const agent = ctx.agents.get(id);
      if (!agent) {
        return { kind: "error", text: "agent missing" };
      }
      const existing = agent.ctx.tools.get("ts_echo");
      const all = agent.ctx.tools.getAll();
      const cwd = agent.session && agent.session.header ? String(agent.session.header.cwd || "") : "";
      scopedRestriction = agent.ctx.tools.restrict({ deny: ["ts_echo"] });
      const afterRestrict = agent.ctx.tools.get("ts_echo");
      return {
        kind: "success",
        text: agent.id + "|" + agent.agentId + "|" + agent.status + "|" + cwd + "|"
          + all.length + "|" + (existing ? "ok" : "missing") + "|"
          + (afterRestrict ? "visible" : "hidden") + "|" + ctx.agents.list().length,
      };
    },
  });
  ctx.commands.register({
    name: "ts-scope-clear",
    description: "Release the agent-scoped tool restriction",
    handler: () => {
      if (scopedRestriction) {
        scopedRestriction();
        scopedRestriction = null;
      }
      return { kind: "success", text: "cleared" };
    },
  });
  ctx.commands.register({
    name: "ts-scope-guard",
    description: "Install a guard on an agent-scoped context",
    input: { hint: "<agent-id>" },
    handler: (invocation: any) => {
      const id = String(invocation && invocation.rawInput ? invocation.rawInput : "").trim();
      const agent = ctx.agents.get(id);
      if (!agent) {
        return { kind: "error", text: "agent missing" };
      }
      scopedGuard = agent.ctx.tools.guard((exec: any) => {
        if (exec && exec.name === "ts_echo" && exec.arguments && exec.arguments.text === "scoped") {
          return "blocked by scoped guard";
        }
        return undefined;
      });
      return { kind: "success", text: "guarded" };
    },
  });
  ctx.commands.register({
    name: "ts-scope-guard-clear",
    description: "Release the agent-scoped guard",
    handler: () => {
      if (scopedGuard) {
        scopedGuard();
        scopedGuard = null;
      }
      return { kind: "success", text: "cleared" };
    },
  });
  ctx.commands.register({
    name: "ts-agent-inject",
    description: "Inject a message into an agent through the agents facade",
    input: { hint: "<agent-id>" },
    handler: (invocation: any) => {
      const id = String(invocation && invocation.rawInput ? invocation.rawInput : "").trim();
      const agent = ctx.agents.get(id);
      if (!agent) {
        return { kind: "error", text: "agent missing" };
      }
      agent.inject(createUserMessage({ content: [{ type: "text", text: "from-ts" }] }));
      const inbox = agent.inbox;
      return {
        kind: "success",
        text: String(inbox.nextTurn.length) + "|" + String(inbox.nextStep.length)
          + "|" + String(inbox.hasPending) + "|" + String(agent.session.id),
      };
    },
  });
  ctx.commands.register({
    name: "ts-scope-tool",
    description: "Register a tool through an agent-scoped context",
    input: { hint: "<agent-id>" },
    handler: (invocation: any) => {
      const id = String(invocation && invocation.rawInput ? invocation.rawInput : "").trim();
      const agent = ctx.agents.get(id);
      if (!agent) {
        return { kind: "error", text: "agent missing" };
      }
      scopedTool = agent.ctx.tools.register(defineTool({
        name: "ts_scoped",
        description: "Agent-scoped TypeScript tool",
        parameters: { text: { type: "string", required: true } },
        output: {
          schema: {
            type: "object",
            additionalProperties: false,
            properties: { text: { type: "string" } },
          },
          render: (_args: any, value: any) => [{ type: "text", text: value.text }],
        },
        execute: (args: any) => ({ text: "scoped:" + args.text }),
      }));
      return { kind: "success", text: "registered" };
    },
  });
  ctx.commands.register({
    name: "ts-scope-tool-clear",
    description: "Remove the agent-scoped tool",
    handler: () => {
      if (scopedTool) {
        scopedTool();
        scopedTool = null;
      }
      return { kind: "success", text: "cleared" };
    },
  });
  ctx.commands.register({
    name: "ts-agent-create",
    description: "Create an agent through the agents facade",
    handler: () => ctx.agents.create({}).then((handle: any) => {
      createdAgent = handle;
      return {
        kind: "success",
        text: String(handle.agent.id) + "|" + String(handle.agent.status)
          + "|" + String(handle.agent.session.id),
      };
    }, (error: any) => ({
      kind: "error",
      text: error && error.message ? String(error.message) : String(error),
    })),
  });
  ctx.commands.register({
    name: "ts-agent-dispose",
    description: "Dispose the agent created through the agents facade",
    handler: () => {
      if (!createdAgent) {
        return { kind: "success", text: "none" };
      }
      const handle = createdAgent;
      createdAgent = null;
      return handle.dispose().then(() => ({ kind: "success", text: "disposed" }));
    },
  });
  ctx.commands.register({
    name: "ts-session-create",
    description: "Create a session through the sessions facade",
    input: { hint: "<cwd>" },
    handler: (invocation: any) => {
      const cwd = String(invocation && invocation.rawInput ? invocation.rawInput : "").trim();
      const session = ctx.sessions.create({ meta: { cwd: cwd } });
      return {
        kind: "success",
        text: String(session.id) + "|" + String(session.header.cwd)
          + "|" + String(session.header.isSeeded),
      };
    },
  });
  ctx.commands.register({
    name: "ts-session-fork",
    description: "Fork a session through the sessions facade",
    input: { hint: "<session-id>" },
    handler: (invocation: any) => {
      const id = String(invocation && invocation.rawInput ? invocation.rawInput : "").trim();
      const source = ctx.sessions.get(id);
      if (!source) {
        return { kind: "error", text: "session missing" };
      }
      const child = ctx.sessions.fork(source);
      return {
        kind: "success",
        text: String(child.id) + "|" + String(child.header.parentSession)
          + "|" + String(child.header.isSeeded),
      };
    },
  });
  ctx.commands.register({
    name: "ts-settings",
    description: "Exercise the settings namespace facade",
    async handler() {
      const settings = ctx.settings;
      settings.configure({ auto: false }, ctx);
      if (!settings.writable || !settings.documentPath) {
        return { kind: "error", text: "settings unavailable" };
      }
      const schema = Schema.object({
        prefix: Schema.string().default("initial"),
      });
      const scope = settings.register("ts-test", schema, { base: { prefix: "base" } });
      const initial = String(scope.get().prefix);
      let watched = "none";
      scope.watch((next: any, prev: any) => {
        watched = String(prev && prev.prefix) + ">" + String(next && next.prefix);
      });
      let row: any = null;
      const described = settings.describe({ redactSecrets: true });
      for (let index = 0; index < described.length; index++) {
        if (described[index].ns === "ts-test") {
          row = described[index];
        }
      }
      if (!row) {
        return { kind: "error", text: "namespace missing" };
      }
      await settings.mutate("ts-test", [{ op: "set", path: ["prefix"], value: "changed" }], row.revision);
      let after: any = null;
      const updated = settings.describe();
      for (let index = 0; index < updated.length; index++) {
        if (updated[index].ns === "ts-test") {
          after = updated[index];
        }
      }
      let conflict = "no";
      try {
        await settings.update("ts-test", { prefix: "bad" }, row.revision);
      } catch (_) {
        conflict = "yes";
      }
      await settings.replace("ts-test", { prefix: "replaced", extra: "x" }, after.revision);
      let final: any = null;
      const finalRows = settings.describe();
      for (let index = 0; index < finalRows.length; index++) {
        if (finalRows[index].ns === "ts-test") {
          final = finalRows[index];
        }
      }
      return {
        kind: "success",
        text: initial + "|" + String(scope.get().prefix) + "|" + watched + "|"
          + conflict + "|" + String(final ? final.value.prefix : "") + "|"
          + String(final && final.value.extra !== undefined ? final.value.extra : "none")
          + "|" + String(final ? "ok" : "missing"),
      };
    },
  });
  ctx.commands.register({
    name: "ts-session",
    description: "Exercise the sessions facade",
    input: { hint: "<session-id>" },
    handler: (invocation: any) => {
      const id = String(invocation && invocation.rawInput ? invocation.rawInput : "").trim();
      const session = ctx.sessions.get(id);
      if (!session) {
        return { kind: "error", text: "session missing" };
      }
      const nodeCount = session.surface && session.surface.nodes ? session.surface.nodes.length : 0;
      const before = session.snapshotEvents().length;
      const appended = session.append("test/custom", { value: "appended" });
      const after = session.snapshotEvents().length;
      const last = session.eventAt(appended.seq);
      const listed = ctx.sessions.list();
      return {
        kind: "success",
        text: String(session.id) + "|" + String(session.header.cwd || "") + "|" + String(session.cwd || "")
          + "|" + before + "|" + after + "|" + (last ? last.type : "missing")
          + "|" + nodeCount + "|" + listed.length + "|" + String(session.events.length),
      };
    },
  });
  ctx.commands.register({
    name: "ts-file",
    description: "Exercise host-mediated file capabilities",
    input: { hint: "<path>" },
    handler(invocation: any) {
      const path = String(invocation && invocation.rawInput ? invocation.rawInput : "").trim();
      try {
        const caps = ctx.get("pluginCapabilities");
        const written = caps.writeFile({ path: path, data: "aGVsbG8=" });
        const read = caps.readFile({ path: path });
        return {
          kind: "success",
          text: String(written.bytesWritten) + "|" + String(read.length) + "|"
            + String(read.eof) + "|" + (read.data === "aGVsbG8=" ? "data" : "other"),
        };
      } catch (error) {
        return { kind: "error", text: error && (error as any).message ? String((error as any).message) : String(error) };
      }
    },
  });
  ctx.commands.register({
    name: "ts-http",
    description: "Exercise host-mediated HTTP capabilities",
    handler() {
      try {
        const caps = ctx.get("pluginCapabilities");
        const result = caps.sendHttp({ url: "http://127.0.0.1:9/", method: "GET" });
        return { kind: "success", text: String(result.status) };
      } catch (error) {
        return { kind: "error", text: error && (error as any).message ? String((error as any).message) : String(error) };
      }
    },
  });
});
