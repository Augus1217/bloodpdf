using Wasmtime;

// Produce native code only from the same trusted Wasm bundled in the SDK.
// Keep the original module for other platforms and Wasmtime versions.
using var engine = new Engine();
using var module = Module.FromBytes(engine, "bloodpdf.wasm", File.ReadAllBytes(args[0]));
if (module.Imports.Count != 0)
    throw new InvalidDataException("Expected a zero-import renderer.");
File.WriteAllBytes(args[1], module.Serialize());
