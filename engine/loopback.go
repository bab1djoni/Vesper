//go:build loopback

package main

/*
#include <stdint.h>
typedef struct Session Session;
Session *vesper_loopback(const uint8_t *hash, uint16_t port);
*/
import "C"
import "unsafe"

func openLoopback(hash [20]byte, port int) *session {
	return &session{C.vesper_loopback((*C.uint8_t)(unsafe.Pointer(&hash[0])), C.uint16_t(port))}
}
