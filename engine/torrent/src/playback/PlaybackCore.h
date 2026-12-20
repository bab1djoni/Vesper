#pragma once
#include <stddef.h>
#include <stdint.h>

// UTF-8 JSON. Release each non-null result once, using the same library.
char *vesper_decide(const uint8_t *input, size_t length);
void vesper_release(char *reply);
// Borrow the raw JSON file bytes separately. Release the reply with vesper_release.
char *vesper_storage_save(const uint8_t *metadata, size_t length, const uint8_t *data, size_t size);
// JSON metadata and borrowed image bytes. Returns 1 on successful storage.
uint8_t vesper_store_poster(const uint8_t *input, size_t length, const uint8_t *data, size_t size);
