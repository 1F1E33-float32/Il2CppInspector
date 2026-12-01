# Frontends

Translate one method's architecture-specific instructions into the shared intermediate representation. Each frontend owns instruction decoding, parameter/return locations, hidden arguments and the mapping from native call targets to Common's method identities. Preserve one-to-many mappings for shared generic implementations.

Read method bytes and image information from Common. Validate instruction operands and branch targets, and attach source locations to translated operations. Describe unsupported instructions explicitly so the pipeline can report partial or unsupported recovery.

Start in [Wasm](Wasm/README.md). `IManagedFrontend` provides the architecture-neutral translation, ABI signature binding, indirect table resolution and runtime helper identification (`RuntimeHelperInfo` / `RuntimeHelperLayoutHints`) consumed by `Recovery`. Add native-architecture directories when their translators are implemented. File-format parsing and IL2CPP registration discovery stay in Common's `FileFormatStreams` and `Architectures` directories.
