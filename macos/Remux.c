// The download helper runs this in a private directory with fixed file names.
#include <vlc/vlc.h>
#include <unistd.h>
#include <stdlib.h>

int main(void) {
    if (access("input.ts", R_OK) || !access("output.mp4", F_OK)) return 1;
    const char *args[] = { "--quiet", "--aout=dummy", "--vout=dummy", "--no-osd" };
    libvlc_instance_t *vlc = libvlc_new(4, args);
    if (!vlc) return 1;
    char *source = realpath("input.ts", NULL);
    libvlc_media_t *media = source ? libvlc_media_new_path(vlc, source) : NULL;
    free(source);
    if (!media) { libvlc_release(vlc); return 1; }
    libvlc_media_add_option(media, ":sout=#std{access=file,mux=mp4,dst=output.mp4}");
    libvlc_media_add_option(media, ":sout-all");
    libvlc_media_player_t *player = libvlc_media_player_new_from_media(media);
    libvlc_media_release(media);
    int status = 1;
    if (player && libvlc_media_player_play(player) == 0) {
        for (int i = 0; i < 6000; ++i) {
            usleep(100000);
            libvlc_state_t state = libvlc_media_player_get_state(player);
            if (state == libvlc_Ended) { status = 0; break; }
            if (state == libvlc_Error || state == libvlc_Stopped) break;
        }
        libvlc_media_player_stop(player);
    }
    if (player) libvlc_media_player_release(player);
    libvlc_release(vlc);
    return status;
}
