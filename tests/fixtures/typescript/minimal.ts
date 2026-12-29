import { definePlugin } from "../../../sdk/typescript/dsh-plugin.ts";
import { defineTool } from "../../../sdk/typescript/compat/dsh-tools.ts";

export default definePlugin({
  name: "test/typescript-minimal",
  inject: [],
}, (ctx, config) => {
  const prefix = config && config.prefix ? String(config.prefix) : "echo";
  let eventCount = 0;
  ctx.on("tools/change", () => {
    eventCount++;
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
});
