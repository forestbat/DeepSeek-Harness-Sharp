function makeSchema(kind?: string, fields?: any): any {
  const state = JSON.parse("{}");
  state.kind = kind ?? "any";
  state.fields = fields ? fields : null;
  state.required = false;
  state.hasDefault = false;
  state.defaultValue = undefined;
  state.descriptionValue = undefined;
  state.role = undefined;
  state.items = null;
  const schema = JSON.parse("{}");
  schema.kind = state.kind;
  schema.state = state;
  schema.default = (value: any): any => {
    state.hasDefault = true;
    state.defaultValue = value;
    return schema;
  };
  schema.required = (): any => {
    state.required = true;
    return schema;
  };
  schema.description = (text: any): any => {
    state.descriptionValue = String(text);
    return schema;
  };
  schema.role = (name: any): any => {
    state.role = String(name);
    return schema;
  };
  schema.array = (items?: any): any => {
    if (items !== undefined) {
      state.items = items;
      state.kind = "array";
    }
    return schema;
  };
  const chain = (): any => schema;
  const methods = [
    "pattern", "min", "max", "step", "alias",
    "hidden", "disabled", "deprecated", "extra", "meta", "object", "dict", "union",
    "intersect", "transform", "computed", "validate", "toJSON", "toString", "comment", "example",
  ];
  for (const method of methods) {
    schema[method] = chain;
  }
  schema["~standard"] = {
    validate: (value: any): any => validateSchema(schema, value),
  };
  return schema;
}

function validateSchema(schema: any, value: any): any {
  const state = schema.state;
  if (state.kind === "object") {
    const input = value && typeof value === "object" ? value : {};
    const fields = state.fields ? state.fields : JSON.parse("{}");
    const result = JSON.parse("{}");
    const keys = Object.keys(fields);
    for (let index = 0; index < keys.length; index++) {
      const key = keys[index];
      const validated = validateSchema(fields[key], input[key]);
      if (validated.issues) {
        return validated;
      }
      if (validated.value !== undefined) {
        result[key] = validated.value;
      }
    }
    return { value: result };
  }
  if (value === undefined || value === null) {
    if (state.hasDefault) {
      return { value: state.defaultValue };
    }
    if (state.required) {
      return { issues: [{ message: "required" }] };
    }
    return { value: undefined };
  }
  return { value: value };
}

const Schema = JSON.parse("{}");
Schema.object = (fields: any): any => makeSchema("object", fields);
for (const name of [
  "string", "number", "natural", "boolean", "array", "dict", "union", "intersect",
  "any", "const", "literal", "tuple", "is", "transform",
]) {
  Schema[name] = (..._args: any[]): any => makeSchema(name);
}
Schema.from = (): any => makeSchema();

export default Schema;
export { Schema };
