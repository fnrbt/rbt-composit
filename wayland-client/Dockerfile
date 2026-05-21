FROM ubuntu:24.04

# Locale first — fixes "C is not a UTF-8 locale" everywhere
RUN apt-get update && apt-get install -y --no-install-recommends locales \
    && sed -i 's/# en_US.UTF-8/en_US.UTF-8/' /etc/locale.gen \
    && locale-gen \
    && apt-get install -y --no-install-recommends \
    # Shell & core tools
    bash bash-completion sudo less vim nano curl wget git htop \
    # Terminal
    foot \
    # GTK apps
    mousepad thunar nautilus eog evince \
    gnome-calculator gnome-system-monitor gnome-text-editor \
    # Qt/KDE apps
    qtwayland5 kate dolphin kcalc \
    # Fonts & theming
    fonts-dejavu fonts-noto-core fontconfig \
    adwaita-icon-theme hicolor-icon-theme \
    # Runtime deps
    dbus-x11 libgtk-4-1 libgtk-3-0 \
    && rm -rf /var/lib/apt/lists/*

# Create user matching host (uid=1002, gid=1002)
RUN groupadd -g 1002 will \
    && useradd -m -u 1002 -g 1002 -s /bin/bash will \
    && echo 'will ALL=(ALL) NOPASSWD:ALL' > /etc/sudoers.d/will

# Build font cache as root so it's baked into the image
RUN fc-cache -f

ENV LANG=en_US.UTF-8
ENV LANGUAGE=en_US:en
ENV LC_ALL=en_US.UTF-8
ENV XDG_RUNTIME_DIR=/run/user/1002
ENV WAYLAND_DISPLAY=wayland-0
ENV XCURSOR_THEME=Adwaita
ENV XCURSOR_SIZE=24
ENV QT_QPA_PLATFORM=wayland
ENV GDK_BACKEND=wayland

USER will
WORKDIR /home/will

CMD ["sleep", "infinity"]
