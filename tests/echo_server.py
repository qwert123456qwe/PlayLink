import socket, sys, threading

host = sys.argv[1] if len(sys.argv) > 1 else '127.0.0.2'
tcp_port = int(sys.argv[2]) if len(sys.argv) > 2 else 25565
udp_port = int(sys.argv[3]) if len(sys.argv) > 3 else 24642

def tcp_server():
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    s.bind((host, tcp_port))
    s.listen(16)
    while True:
        c, _ = s.accept()
        def handle(c=c):
            try:
                while True:
                    d = c.recv(65536)
                    if not d:
                        break
                    c.sendall(d)
            except Exception:
                pass
            finally:
                try: c.close()
                except Exception: pass
        threading.Thread(target=handle, daemon=True).start()

def udp_server():
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.bind((host, udp_port))
    while True:
        d, addr = s.recvfrom(65535)
        s.sendto(d, addr)

threading.Thread(target=tcp_server, daemon=True).start()
threading.Thread(target=udp_server, daemon=True).start()
print('READY', flush=True)
threading.Event().wait()