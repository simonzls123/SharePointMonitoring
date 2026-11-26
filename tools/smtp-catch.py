# Minimal local SMTP catcher for verifying real email send end-to-end.
# Listens on 127.0.0.1:2525, writes each received message to %TEMP%\smtp-catch.txt.
# Usage: python smtp-catch.py
import smtpd, asyncore, os, datetime

OUT = os.path.join(os.environ.get('TEMP', '.'), 'smtp-catch.txt')
open(OUT, 'w').close()  # truncate on start

class Catcher(smtpd.SMTPServer):
    def process_message(self, peer, mailfrom, rcpttos, data, **kw):
        with open(OUT, 'ab') as f:
            f.write(b'=== MSG ' + datetime.datetime.now().isoformat().encode() + b' ===\n')
            f.write(('FROM=%s TO=%s\n' % (mailfrom, rcpttos)).encode())
            f.write(data if isinstance(data, bytes) else data.encode('utf-8', 'replace'))
            f.write(b'\n\n')
        print('CAUGHT mail from %s to %s (%d bytes)' % (mailfrom, rcpttos, len(data)), flush=True)
        return None

print('SMTP catcher on 127.0.0.1:2525 -> ' + OUT, flush=True)
Catcher(('127.0.0.1', 2525), None)
asyncore.loop()
