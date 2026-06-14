CC      ?= cc
CFLAGS  ?= -O2 -Wall -fPIC
SECDIR  ?= /usr/lib64/security

pam_composit_keyring.so: pam_composit_keyring.c
	$(CC) -shared $(CFLAGS) -o $@ $< -lpam

install: pam_composit_keyring.so
	install -Dm755 pam_composit_keyring.so $(DESTDIR)$(SECDIR)/pam_composit_keyring.so

clean:
	rm -f pam_composit_keyring.so

.PHONY: install clean
