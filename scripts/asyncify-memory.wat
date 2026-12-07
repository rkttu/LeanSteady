;; SPDX-FileCopyrightText: 2026 LeanSteady contributors
;; SPDX-License-Identifier: MIT

(module
  ;; Publish the kernel's RAM as the WASI Preview 1 "memory" export.
  ;; Both env.memory imports resolve to the same Wasmtime Memory object.
  (import "env" "memory" (memory 175 65536))
  (export "memory" (memory 0))

  ;; 32 MiB for suspended Wasm stacks, outside the kernel's RAM.
  (memory (export "poc_asyncify_memory") 512 512)
)
