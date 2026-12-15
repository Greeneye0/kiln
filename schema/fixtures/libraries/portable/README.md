# Binding 1 compatibility vectors

These files specify an offline test corpus. They reserve no ABI slot and expose no C or Lua adapter. The managed test uses the actual C# shape validator, provider and caller. The C11 test is an independent reader and lifetime control for the same bytes.

Each record starts with a two-byte total size, a one-byte revision (1) and a one-byte shape code (1). The payload contains a signed 32-bit tier, an unsigned 64-bit amount, a one-byte tag length and exactly that many copied bytes. Integers in the corpus are little-endian. The tier is either −1 or 42. The maximum tag is four bytes. The public value shape is in [provider.json](provider.json).

A binding with exact unsigned integers accepts both `ok` and `integerOnly`. A binary64-only number conversion must refuse the latter before a callback, including 2⁵³ + 1. The exact 2⁵³ control must survive. Other rows exercise malformed size, unsupported revision or type, an unknown enum and an excessive buffer. A short or unknown table must be refused before reading the next field. A released token stays invalid after a later admission.

A future adapter must run these vectors through its real host and repeat drain and collection tests. The current tests cannot qualify an adapter that does not exist.
