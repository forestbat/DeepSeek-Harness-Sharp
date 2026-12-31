import { definePlugin } from "../../../sdk/typescript/dsh-plugin.ts";
import { defineTool } from "../../../sdk/typescript/compat/dsh-tools.ts";
import { createUserMessage } from "../../../sdk/typescript/compat/dsh-llm.ts";
import Schema from "../../../sdk/typescript/compat/schemastery.ts";

function textError(error: any): string {
  return error && error.message ? String(error.message) : String(error);
}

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
  let llmAdapterDispose: any = null;
  let lastAssembly = "none";
  let abortState = "none";
  ctx.on("tools/change", () => {
    eventCount++;
  });
  ctx.on("agent/created", (payload: any) => {
    const agent = payload && payload.agent ? payload.agent : null;
    lastAgentCreated = agent
      ? String(agent.id) + ":" + (agent.ctx && agent.ctx.tools ? "ctx" : "noctx")
      : "missing";
  });
  ctx.on("system-prompt/assemble", (assembly: any, _context: any, next: any) => {
    const current = next();
    if (!current) {
      return current;
    }
    const sections = current.sections ? current.sections.slice() : [];
    lastAssembly = String(sections.length);
    sections.push({ name: "test:assembly-ts", text: "from-ts-assembly", dynamic: false });
    return {
      sections: sections,
      contexts: current.contexts || [],
      tools: current.tools || [],
      variables: current.variables || {},
    };
  });
  ctx.on("agent/request-error", (payload: any, next: any) => {
    if (payload && payload.failure && payload.failure.code === "TS_RETRY") {
      return { kind: "retry" };
    }
    return next();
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
          agentId: { type: "string" },
          sessionId: { type: "string" },
          hasSignal: { type: "boolean" },
        },
      },
      render: (_args: any, value: any) => [{ type: "text", text: value.text }],
    },
    isConcurrencySafe: (args: any) => args && args.text === "safe",
    presentResult: (args: any, result: any) => {
      if (args && args.text === "present") {
        return {
          kind: "present",
          valueText: result && result.value ? String(result.value.text) : "",
        };
      }
      return undefined;
    },
    presentCall: (args: any) => ({
      kind: "call",
      text: args && args.text !== undefined ? String(args.text) : "",
    }),
    finalizeContent: (_exec: any, result: any) => {
      if (result && result.value && result.value.text === prefix + ":finalize") {
        return [{ type: "text", text: "finalized:" + String(result.value.text) }];
      }
      return undefined;
    },
    execute: (args: any, exec: any) => {
      return {
        text: prefix + ":" + args.text,
        count: args.text.length,
        events: eventCount,
        agentId: exec && exec.agent ? String(exec.agent.id || "") : "",
        sessionId: exec && exec.session ? String(exec.session.id || "") : "",
        hasSignal: Boolean(exec && exec.signal),
      };
    },
  }));
  ctx.tools.register(defineTool({
    name: "ts_wait",
    description: "Wait until the tool execution signal aborts",
    parameters: {},
    output: {
      schema: {
        type: "object",
        additionalProperties: false,
        properties: { done: { type: "boolean" } },
      },
      render: (_args: any, value: any) => [{ type: "text", text: String(value.done) }],
    },
    execute: (_args: any, exec: any) => new Promise((resolve: any) => {
      if (exec.signal && exec.signal.aborted) {
        abortState = "early";
        resolve({ done: false });
        return;
      }
      abortState = "waiting";
      exec.signal.addEventListener("abort", () => {
        abortState = "aborted";
        resolve({ done: false });
      });
    }),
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
  ctx.commands.register({
    name: "ts-cordis",
    description: "Exercise Cordis-compatible context events, isolation, plugin and inject",
    async handler() {
      const order: string[] = [];
      let onceCount = 0;
      let parallelCount = 0;
      ctx.on("ts-local", (value: any) => { order.push("a" + String(value)); });
      ctx.on("ts-local", (value: any) => { order.push("b" + String(value)); }, { prepend: true });
      ctx.once("ts-local-once", () => { onceCount++; });
      ctx.emit("ts-local-once");
      ctx.emit("ts-local-once");
      ctx.emit("ts-local", 1);
      ctx.on("ts-parallel", (value: any) => { parallelCount += Number(value); });
      await ctx.parallel("ts-parallel", 2);
      ctx.on("ts-serial", (value: any) => value === 1 ? undefined : "serial:" + String(value));
      const serialValue = await ctx.serial("ts-serial", 5);
      ctx.on("ts-bail", (value: any) => value === 2 ? "bail:" + String(value) : undefined);
      const bailValue = ctx.bail("ts-bail", 2);
      ctx.on("ts-waterfall", (value: any, next: any) => "w:" + String(next()));
      const waterfallValue = ctx.waterfall("ts-waterfall", 3, () => "inner");
      const isolated = ctx.isolate("ts-isolated");
      isolated.provide("ts-isolated", "child");
      const parentIsolated = ctx.get("ts-isolated");
      const childIsolated = isolated.get("ts-isolated");
      let nestedDisposed = "active";
      const fiber = ctx.plugin({
        apply: (child: any, config: any) => {
          child.provide("ts-nested", config.value);
          return () => { nestedDisposed = "disposed"; };
        },
      }, { value: "ok" });
      const nestedValue = ctx.get("ts-nested");
      fiber.dispose();
      let injected = "missing";
      ctx.inject(["credentials", "storage", "storageDomain", "fs", "subprocess", "skills",
        "compaction", "webServer", "llm"], (scoped: any) => {
        injected = scoped.credentials && scoped.storageDomain && scoped.fs && scoped.subprocess
          && scoped.skills && scoped.compaction && scoped.webServer && scoped.llm ? "ok" : "missing";
        return undefined;
      });
      return {
        kind: "success",
        text: [
          order.join(","),
          String(onceCount),
          String(parallelCount),
          String(serialValue),
          String(bailValue),
          String(waterfallValue),
          String(parentIsolated),
          String(childIsolated),
          String(nestedValue),
          nestedDisposed,
          injected,
        ].join("|"),
      };
    },
  });
  ctx.commands.register({
    name: "ts-assembly",
    description: "Return the last system prompt assembly section count observed by the plugin",
    handler: () => ({ kind: "success", text: lastAssembly }),
  });
  ctx.commands.register({
    name: "ts-abort-state",
    description: "Return whether the waiting tool observed an abort signal",
    handler: () => ({ kind: "success", text: abortState }),
  });
  ctx.commands.register({
    name: "ts-credentials",
    description: "Exercise the credentials service facade",
    async handler() {
      const ref = "TS_PLUGIN_CREDENTIAL_TEST";
      await ctx.credentials.set(ref, "secret-value");
      const resolved = await ctx.credentials.resolve(ref);
      const described = await ctx.credentials.describe(ref);
      await ctx.credentials.unset(ref);
      const after = await ctx.credentials.describe(ref);
      const key = "test-record/one";
      const modified = await ctx.credentials.modifyRecord(key, (current: any) => ({
        kind: "api-key",
        key: "abc",
        previous: current ? "yes" : "no",
      }));
      const read = await ctx.credentials.readRecord(key);
      const list = await ctx.credentials.listRecords();
      const recordDescription = await ctx.credentials.describeRecord(key);
      await ctx.credentials.deleteRecord(key);
      const afterDelete = await ctx.credentials.describeRecord(key);
      return {
        kind: "success",
        text: [
          resolved ? String(resolved.value) + ":" + String(resolved.source) : "missing",
          described.configured === true ? "yes" : "no",
          after.configured === true ? "yes" : "no",
          read && read.key === "abc" ? "read" : "bad",
          list.length > 0 ? "listed" : "empty",
          recordDescription.configured === true ? "yes" : "no",
          afterDelete.configured === true ? "yes" : "no",
          modified && modified.previous === "no" ? "mod" : "plain",
        ].join("|"),
      };
    },
  });
  ctx.commands.register({
    name: "ts-storage",
    description: "Exercise the storage domain service facade",
    input: { hint: "<domain>" },
    async handler(invocation: any) {
      const name = String(invocation && invocation.rawInput ? invocation.rawInput : "").trim();
      const domain = await ctx.storageDomain.open({
        name: name,
        tables: { items: {} },
        global: { initial: { count: 0 } },
      });
      const table = domain.table("items");
      await table.put("a", { v: 1 });
      await table.update("a", (current: any) => ({ v: current.v + 1 }));
      const stored = table.get("a");
      const entries = table.entries();
      const size = table.size;
      const before = domain.global.get();
      await domain.global.set({ count: 7 });
      await domain.close();
      const reopened = await ctx.storageDomain.open({
        name: name,
        tables: { items: {} },
        global: { initial: { count: 0 } },
      });
      const persisted = reopened.table("items").get("a");
      const globalAfter = reopened.global.get();
      const keys = reopened.table("items").keys();
      await reopened.close();
      return {
        kind: "success",
        text: [
          String(stored.v),
          String(entries.length),
          String(size),
          String(before.count),
          String(persisted && persisted.v !== undefined ? persisted.v : "missing"),
          String(globalAfter && globalAfter.count !== undefined ? globalAfter.count : "missing"),
          keys.length === 1 ? keys[0] : "keys",
        ].join("|"),
      };
    },
  });
  ctx.commands.register({
    name: "ts-fs",
    description: "Exercise the filesystem service facade",
    input: { hint: "<path>" },
    async handler(invocation: any) {
      const path = String(invocation && invocation.rawInput ? invocation.rawInput : "").trim();
      const target = await ctx.fs.resolve(path);
      const written = await ctx.fs.writeText(target, "hello");
      const read = await ctx.fs.readText(target);
      const info = await ctx.fs.stat(target);
      const edit = await ctx.fs.editText(target, { oldString: "hello", newString: "world", replaceAll: false });
      const afterEdit = await ctx.fs.readText(target);
      const url = await ctx.fs.fileUrl(target);
      const contains = await ctx.fs.contains(target, target);
      const processPath = await ctx.fs.processPath(target);
      return {
        kind: "success",
        text: [
          written.operation,
          read,
          info ? info.type : "none",
          info && info.size !== undefined ? String(info.size) : "size",
          edit.after,
          afterEdit,
          String(url).indexOf("file:") === 0 ? "file" : "bad",
          contains === true ? "yes" : "no",
          processPath && String(processPath).length > 0 ? "path" : "bad",
        ].join("|"),
      };
    },
  });
  ctx.commands.register({
    name: "ts-subprocess",
    description: "Exercise the subprocess service facade",
    async handler() {
      const executable = await ctx.subprocess.resolveExecutable("dotnet");
      const handle = ctx.subprocess.spawn({ argv: [executable, "--version"] });
      const outcome = await handle.done;
      const collected = handle.collected.stdout.readFrom(0);
      const stderr = handle.collected.stderr.readFrom(0);
      await handle.dispose();
      return {
        kind: "success",
        text: [
          String(outcome ? outcome.exitCode : "none"),
          collected && String(collected.text).length > 0 ? "out" : "empty",
          stderr && stderr.nextOffset >= 0 ? "stderr" : "bad",
          handle.pid > 0 ? "pid" : "bad",
        ].join("|"),
      };
    },
  });
  ctx.commands.register({
    name: "ts-skills",
    description: "Exercise the skills service facade",
    async handler() {
      ctx.skills.register({
        name: "ts-skill-def",
        description: "TypeScript test skill",
        content: "body-content",
        source: "bundle:ts",
      });
      const registered = await ctx.skills.get("ts-skill-def");
      const provider = ctx.skills.registerProvider((_control: any) => ({
        name: "ts-local-provider",
        list: (_options: any) => Promise.resolve({
          candidates: [{
            name: "ts-local-skill",
            description: "local",
            source: "custom",
            provider: "ts-local-provider",
          }],
          complete: true,
        }),
        get: (_candidate: any, _options: any) => Promise.resolve({
          name: "ts-local-skill",
          description: "local",
          content: "local-content",
          source: "custom",
          provider: "ts-local-provider",
          invocation: { modelInvocable: true, userInvocable: true },
        }),
      }));
      const listed = await ctx.skills.list();
      const local = await ctx.skills.get("ts-local-skill");
      const names = await ctx.skills.listNames();
      provider();
      return {
        kind: "success",
        text: [
          registered && registered.content === "body-content" ? "registered" : "bad",
          local && local.content === "local-content" ? "local" : "bad",
          listed.length >= 2 ? "listed" : "short",
          names.indexOf("ts-local-skill") >= 0 ? "names" : "noname",
        ].join("|"),
      };
    },
  });
  ctx.commands.register({
    name: "ts-compaction-webserver",
    description: "Check compaction and webserver facades",
    handler() {
      const compaction = ctx.compaction && typeof ctx.compaction.compactNow === "function"
        ? "compaction" : "missing";
      let web = "no";
      try {
        const dispose = ctx.webServer.register({ kind: "exact", path: "/ts-test" });
        dispose();
        web = ctx.webServer.host === "127.0.0.1" ? "web" : "host";
      } catch (error) {
        web = "err:" + textError(error);
      }
      return { kind: "success", text: compaction + "|" + web };
    },
  });
  ctx.commands.register({
    name: "ts-llm-adapter",
    description: "Register a TypeScript LLM adapter and inspect it",
    handler() {
      const adapter = {
        providerInfo: (provider: string) => ({ id: provider, name: "TS Test Adapter" }),
        listModels: (provider: string) => [{ provider: provider, id: "ts-model", name: "TS Model" }],
        resolveModel: (provider: string, model: string) => ({
          provider: provider,
          id: model,
          name: "TS Model",
          contextWindow: 4096,
          defaultMaxTokens: 512,
        }),
        stream: (options: any) => [{
          type: "text-delta",
          index: 0,
          text: "adapter:" + String(options.model),
        }, {
          type: "finish",
          reason: { kind: "stop" },
        }],
      };
      llmAdapterDispose = ctx.llm.registerAdapter(["ts-test-provider"], adapter);
      const providers = ctx.llm.listProviders();
      let found = false;
      for (let index = 0; index < providers.length; index++) {
        if (String(providers[index].id) === "ts-test-provider") {
          found = true;
        }
      }
      const models = ctx.llm.listModels("ts-test-provider");
      const info = ctx.llm.resolveModelInfo("ts-test-provider", "ts-model");
      return {
        kind: "success",
        text: [
          found ? "provider" : "missing",
          models.length > 0 ? String(models[0].id) : "none",
          info ? String(info.contextWindow) : "none",
        ].join("|"),
      };
    },
  });
  ctx.commands.register({
    name: "ts-llm-adapter-dispose",
    description: "Dispose the TypeScript LLM adapter",
    handler() {
      if (llmAdapterDispose) {
        llmAdapterDispose();
        llmAdapterDispose = null;
      }
      return { kind: "success", text: "disposed" };
    },
  });
  ctx.commands.register({
    name: "ts-settings-secrets",
    description: "Exercise settings secret redaction",
    handler() {
      const schema = Schema.object({
        name: Schema.string().default("plain"),
        token: Schema.string().role("secret").default("top-secret"),
      });
      ctx.settings.register("ts-secrets", schema, {});
      const rows = ctx.settings.describe({ redactSecrets: true });
      let row: any = null;
      for (let index = 0; index < rows.length; index++) {
        if (rows[index].ns === "ts-secrets") {
          row = rows[index];
        }
      }
      if (!row) {
        return { kind: "error", text: "namespace missing" };
      }
      let secretPath = "none";
      let secretSet = false;
      for (let index = 0; index < row.secrets.length; index++) {
        if (row.secrets[index].path && row.secrets[index].path.length === 1
          && row.secrets[index].path[0] === "token") {
          secretPath = "token";
          secretSet = row.secrets[index].set === true;
        }
      }
      return {
        kind: "success",
        text: [
          row.value && row.value.name === "plain" ? "plain" : "bad",
          row.value && row.value.token !== undefined ? "leaked" : "redacted",
          secretPath,
          secretSet ? "set" : "unset",
        ].join("|"),
      };
    },
  });
  let settingsWatchValue = "none";
  ctx.commands.register({
    name: "ts-settings-watch",
    description: "Register a watched settings namespace",
    handler() {
      const schema = Schema.object({ flag: Schema.string().default("initial") });
      const scope = ctx.settings.register("ts-watch", schema, {});
      scope.watch((next: any, _previous: any) => {
        settingsWatchValue = next && next.flag !== undefined ? String(next.flag) : "missing";
      });
      return { kind: "success", text: "watching" };
    },
  });
  ctx.commands.register({
    name: "ts-settings-watch-state",
    description: "Return the last watched settings value",
    handler() {
      return { kind: "success", text: settingsWatchValue };
    },
  });
});
