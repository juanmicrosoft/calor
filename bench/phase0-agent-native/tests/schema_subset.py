"""A JSON Schema subset validator (standard library only) for the harness schemas.

Supports type, const, enum, pattern, minLength, minimum, required, properties,
additionalProperties, propertyNames, minProperties, items, minItems and local
$ref (#/$defs/...). Unknown keywords outside that list are an error, so a schema
cannot silently rely on a rule this validator ignores.
"""
import re

SUPPORTED = {"$schema", "$id", "$defs", "title", "description", "default", "type", "const", "enum",
             "pattern", "minLength", "minimum", "required", "properties", "additionalProperties",
             "propertyNames", "minProperties", "items", "minItems", "$ref"}
TYPES = {"object": dict, "array": list, "string": str, "boolean": bool, "null": type(None)}


def _is(value, name):
    if name == "integer":
        return isinstance(value, int) and not isinstance(value, bool)
    if name == "number":
        return isinstance(value, (int, float)) and not isinstance(value, bool)
    return isinstance(value, TYPES[name])


def validate(instance, schema, root=None, path="$"):
    """Return a list of error strings (empty when the instance is valid)."""
    root = root or schema
    unknown = set(schema) - SUPPORTED
    if unknown:
        return ["%s: schema uses unsupported keywords %s" % (path, sorted(unknown))]
    if "$ref" in schema:
        target = root
        for part in schema["$ref"].lstrip("#/").split("/"):
            target = target[part]
        return validate(instance, target, root, path)
    errors = []
    if "type" in schema:
        names = schema["type"] if isinstance(schema["type"], list) else [schema["type"]]
        if not any(_is(instance, n) for n in names):
            return ["%s: expected %s" % (path, "/".join(names))]
    if "const" in schema and instance != schema["const"]:
        errors.append("%s: expected %r" % (path, schema["const"]))
    if "enum" in schema and instance not in schema["enum"]:
        errors.append("%s: %r not in %r" % (path, instance, schema["enum"]))
    if isinstance(instance, str):
        if "pattern" in schema and not re.search(schema["pattern"], instance):
            errors.append("%s: %r does not match %s" % (path, instance, schema["pattern"]))
        if len(instance) < schema.get("minLength", 0):
            errors.append("%s: shorter than %d" % (path, schema["minLength"]))
    if _is(instance, "number") and "minimum" in schema and instance < schema["minimum"]:
        errors.append("%s: below %s" % (path, schema["minimum"]))
    if isinstance(instance, dict):
        for key in schema.get("required", []):
            if key not in instance:
                errors.append("%s: missing %s" % (path, key))
        if len(instance) < schema.get("minProperties", 0):
            errors.append("%s: fewer than %d properties" % (path, schema["minProperties"]))
        properties = schema.get("properties", {})
        extra = schema.get("additionalProperties", True)
        for key, value in instance.items():
            if "propertyNames" in schema:
                errors += validate(key, schema["propertyNames"], root, "%s.<%s>" % (path, key))
            if key in properties:
                errors += validate(value, properties[key], root, "%s.%s" % (path, key))
            elif extra is False:
                errors.append("%s: unexpected property %s" % (path, key))
            elif isinstance(extra, dict):
                errors += validate(value, extra, root, "%s.%s" % (path, key))
    if isinstance(instance, list):
        if len(instance) < schema.get("minItems", 0):
            errors.append("%s: fewer than %d items" % (path, schema["minItems"]))
        if "items" in schema:
            for i, item in enumerate(instance):
                errors += validate(item, schema["items"], root, "%s[%d]" % (path, i))
    return errors
