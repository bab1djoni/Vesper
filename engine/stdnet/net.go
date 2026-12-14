// Pion references anet even when WebTorrent is disabled. Stay on public Go
// APIs and respect Android's interface enumeration restrictions.
package anet

import "net"

func Interfaces() ([]net.Interface, error) { return net.Interfaces() }
func InterfaceAddrs() ([]net.Addr, error) { return net.InterfaceAddrs() }
func InterfaceAddrsByInterface(n *net.Interface) ([]net.Addr, error) { return n.Addrs() }
