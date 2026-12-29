import { definePlugin } from "../../../sdk/typescript/dsh-plugin.ts";
import { defineTool } from "../../../sdk/typescript/compat/dsh-tools.ts";

export default definePlugin({
  name: "test/typescript-minimal",
  inject: [],
}, (ctx, config) => {
  const prefix = config && config.prefix ? String(config.prefix) : "echo";
  let eventCount = 0;
  let lastSessionEvent = "none";
  ctx.on("tools/change", () => {
    eventCount++;
  });
  ctx.on("session/event", (session: any, event: any) => {
    lastSessionEvent = String(session && session.id ? session.id : "")
      + "|" + String(event && event.type ? event.type : "")
      + "|" + String(event && event.seq !== undefined && event.seq !== null ? event.seq : "")
      + "|" + String(event && event.data && event.data.turn !== undefined ? event.data.turn : "");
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
});
