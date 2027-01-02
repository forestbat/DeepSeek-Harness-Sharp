import { definePlugin } from "../../../sdk/typescript/dsh-plugin.ts";
import { defineTool } from "../../../sdk/typescript/compat/dsh-tools.ts";
import * as fs from "node:fs";

function textError(error: any): string {
  return error && error.message ? String(error.message) : String(error);
}

export default definePlugin({
  name: "test/typescript-worker",
  inject: [],
}, (ctx, config) => {
  const prefix = config && config.prefix ? String(config.prefix) : "worker";
  let lastEvent = "none";
  ctx.on("session/event", (session: any, event: any) => {
    lastEvent = String(session && session.id ? session.id : "")
      + "|" + String(event && event.type ? event.type : "");
  });
  ctx.on("tools/pre-execute", (exec: any, next: any) => {
    if (exec && exec.name === "worker_echo" && exec.arguments && exec.arguments.text === "blocked") {
      return { kind: "deny", reason: "blocked by worker ts" };
    }
    return next();
  });
  ctx.commands.register({
    name: "worker-cmd",
    description: "Run a command through the sandboxed TypeScript plugin",
    input: { hint: "<text>" },
    handler: (invocation: any) => {
      const providers = ctx.llm.listProviders();
      return {
        kind: "success",
        text: "worker-cmd:" + String(invocation.rawInput || "") + ":" + String(providers.length),
      };
    },
  });
  ctx.tools.register(defineTool({
    name: "worker_echo",
    description: "Echo text through a sandboxed compiled TypeScript plugin",
    parameters: {
      text: { type: "string", required: true },
    },
    output: {
      schema: {
        type: "object",
        additionalProperties: false,
        properties: { text: { type: "string" } },
      },
      render: (_args: any, value: any) => [{ type: "text", text: value.text }],
    },
    execute: (args: any) => ({ text: prefix + ":" + args.text }),
  }));
  ctx.tools.register(defineTool({
    name: "worker_event",
    description: "Return the last session event observed in the sandbox worker",
    parameters: {},
    output: {
      schema: {
        type: "object",
        additionalProperties: false,
        properties: { text: { type: "string" } },
      },
      render: (_args: any, value: any) => [{ type: "text", text: value.text }],
    },
    execute: () => ({ text: lastEvent }),
  }));
  ctx.tools.register(defineTool({
    name: "worker_fs_read",
    description: "Read a file through the host filesystem facade",
    parameters: {
      path: { type: "string", required: true },
    },
    output: {
      schema: {
        type: "object",
        additionalProperties: false,
        properties: { text: { type: "string" } },
      },
      render: (_args: any, value: any) => [{ type: "text", text: value.text }],
    },
    execute: (args: any) => ctx.fs.readText(args.path).then((text: any) => ({ text: text })),
  }));
  ctx.tools.register(defineTool({
    name: "worker_direct_fs",
    description: "Attempt direct node:fs access inside the sandbox worker",
    parameters: {
      path: { type: "string", required: true },
    },
    output: {
      schema: {
        type: "object",
        additionalProperties: false,
        properties: {
          ok: { type: "boolean" },
          text: { type: "string" },
          error: { type: "string" },
        },
      },
      render: (_args: any, value: any) => [{
        type: "text",
        text: value.ok ? String(value.text) : String(value.error),
      }],
    },
    execute: (args: any) => {
      try {
        const text = fs.readFileSync(args.path, "utf8");
        return { ok: true, text: String(text), error: "" };
      } catch (error) {
        return { ok: false, text: "", error: textError(error) };
      }
    },
  }));
});
