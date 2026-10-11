"""Kolay Fatura PHP testleri için yerel sahte SMTP sunucusu (yalnızca 127.0.0.1, şifresiz; gerçek posta göndermez).

Kullanım:  python -I tests/fake_smtp.py <port>   →  KF_SMTP_TEST_PORT=<port> php tests/run.php
EHLO / AUTH LOGIN / MAIL FROM / RCPT TO / DATA / QUIT konuşmasını yürütür; "reddet.test" alıcısını 550 ile reddeder.
Alınan iletiyi doğrular (From, To, base64 gövdede kod) ve standart çıktıya özet yazar (kod yazılmaz).
"""
import base64
import socket
import sys
import threading


def handle(conn):
    f = conn.makefile("rwb")

    def send(line):
        f.write((line + "\r\n").encode())
        f.flush()

    send("220 sahte-smtp hazir")
    auth_step = 0
    in_data = False
    data = []
    while True:
        raw = f.readline()
        if not raw:
            break
        line = raw.decode("utf-8", "replace").rstrip("\r\n")
        if in_data:
            if line == ".":
                in_data = False
                msg = "\r\n".join(data)
                head, _, body = msg.partition("\r\n\r\n")
                text = base64.b64decode("".join(body.split())).decode("utf-8", "replace")
                ok = "From: Kolay Fatura <fatura@prodos.com.tr>" in head and "Kolay Fatura giriş kodunuz:" in text
                print("ILETI", "GECERLI" if ok else "GECERSIZ", flush=True)
                send("250 kabul" if ok else "554 gecersiz ileti")
                data = []
            else:
                data.append(line[1:] if line.startswith("..") else line)
            continue
        if auth_step == 1:
            auth_step = 2
            send("334 UGFzc3dvcmQ6")
            continue
        if auth_step == 2:
            auth_step = 0
            send("235 kimlik dogrulandi")
            continue
        cmd = line.upper()
        if cmd.startswith("EHLO"):
            f.write(b"250-sahte-smtp\r\n250 AUTH LOGIN\r\n")
            f.flush()
        elif cmd == "AUTH LOGIN":
            auth_step = 1
            send("334 VXNlcm5hbWU6")
        elif cmd.startswith("MAIL FROM:"):
            send("250 tamam")
        elif cmd.startswith("RCPT TO:"):
            send("550 alici reddedildi" if "REDDET.TEST" in cmd else "250 tamam")
        elif cmd == "DATA":
            in_data = True
            send("354 veri")
        elif cmd == "QUIT":
            send("221 hosca kal")
            break
        else:
            send("502 bilinmiyor")
    conn.close()


def main():
    port = int(sys.argv[1])
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", port))
    srv.listen(5)
    print("DINLIYOR", port, flush=True)
    while True:
        conn, _ = srv.accept()
        threading.Thread(target=handle, args=(conn,), daemon=True).start()


if __name__ == "__main__":
    main()
