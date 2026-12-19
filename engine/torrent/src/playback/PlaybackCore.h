#pragma once
#include <stddef.h>
#include <stdint.h>

// UTF-8 JSON. Release each non-null result once, using the same library.
char *vesper_decide(const uint8_t *input, size_t length);
void vesper_release(char *reply);
