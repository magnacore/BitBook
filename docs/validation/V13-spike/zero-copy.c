// SPDX-License-Identifier: GPL-3.0-or-later
//
// V13 follow-up (2026-12-31): plays a clip at its own speed through libmpv's render API into an off-screen EGL surface
// (no window, no sound) and prints the frames per second, the CPU time and the decoder mpv used. Linux with a GPU.
//
//   gcc -O2 -I<mpv sources>/include zero-copy.c -o zero-copy -L<libmpv's folder> -l:libmpv.so.2 -lEGL -lGLESv2
//   ./zero-copy <clip> <hwdec> <1: give mpv the render node, 0: don't> <width> <height> [<profile>]
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <GLES3/gl3.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/resource.h>
#include <time.h>
#include <unistd.h>

#include "mpv/client.h"
#include "mpv/render_gl.h"

enum { WARM_UP_SECONDS = 3, SECONDS = 14 };

static void *get_proc(void *context, const char *name) {
    (void)context;
    return (void *)eglGetProcAddress(name);
}

static double now(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return t.tv_sec + t.tv_nsec / 1e9;
}

static double cpu(void) {
    struct rusage u;
    getrusage(RUSAGE_SELF, &u);
    return u.ru_utime.tv_sec + u.ru_stime.tv_sec + (u.ru_utime.tv_usec + u.ru_stime.tv_usec) / 1e6;
}

static int off_screen_context(void) {
    PFNEGLQUERYDEVICESEXTPROC query_devices = (void *)eglGetProcAddress("eglQueryDevicesEXT");
    PFNEGLGETPLATFORMDISPLAYEXTPROC platform_display = (void *)eglGetProcAddress("eglGetPlatformDisplayEXT");
    EGLDeviceEXT devices[8];
    EGLint count = 0, major, minor, configs = 0;
    query_devices(8, devices, &count);
    EGLDisplay display = platform_display(EGL_PLATFORM_DEVICE_EXT, devices[0], NULL);
    if (!eglInitialize(display, &major, &minor)) return 0;
    eglBindAPI(EGL_OPENGL_ES_API);
    EGLint wanted[] = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES3_BIT, EGL_NONE};
    EGLint version[] = {EGL_CONTEXT_MAJOR_VERSION, 3, EGL_NONE};
    EGLConfig config;
    eglChooseConfig(display, wanted, &config, 1, &configs);
    EGLContext context = eglCreateContext(display, configs ? config : EGL_NO_CONFIG_KHR, EGL_NO_CONTEXT, version);
    return eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, context);
}

int main(int argc, char **argv) {
    if (argc < 6 || !off_screen_context()) return 1;
    int width = atoi(argv[4]), height = atoi(argv[5]);
    GLuint texture, framebuffer;
    glGenTextures(1, &texture);
    glBindTexture(GL_TEXTURE_2D, texture);
    glTexStorage2D(GL_TEXTURE_2D, 1, GL_RGBA8, width, height);
    glGenFramebuffers(1, &framebuffer);
    glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture, 0);

    mpv_handle *mpv = mpv_create();
    mpv_set_option_string(mpv, "vo", "libmpv");
    mpv_set_option_string(mpv, "ao", "null");
    mpv_set_option_string(mpv, "config", "no");
    mpv_set_option_string(mpv, "loop-file", "inf");
    mpv_set_option_string(mpv, "video-timing-offset", "0");
    mpv_set_option_string(mpv, "hwdec", argv[2]);
    if (argc > 6) mpv_set_option_string(mpv, "profile", argv[6]);
    mpv_initialize(mpv);

    mpv_opengl_init_params gl = {get_proc, NULL};
    mpv_opengl_drm_params_v2 drm = {.fd = -1, .render_fd = open("/dev/dri/renderD128", O_RDWR | O_CLOEXEC)};
    mpv_render_param create[] = {
        {MPV_RENDER_PARAM_API_TYPE, MPV_RENDER_API_TYPE_OPENGL},
        {MPV_RENDER_PARAM_OPENGL_INIT_PARAMS, &gl},
        {atoi(argv[3]) ? MPV_RENDER_PARAM_DRM_DISPLAY_V2 : 0, &drm},
        {0, NULL}};
    mpv_render_context *renderer;
    if (mpv_render_context_create(&renderer, mpv, create) < 0) return 1;
    const char *load[] = {"loadfile", argv[1], NULL};
    mpv_command(mpv, load);

    double start = now(), measured_from = 0, cpu_from = 0;
    int frames = 0;
    while (now() - start < SECONDS) {
        while (mpv_wait_event(mpv, 0)->event_id != MPV_EVENT_NONE) {}
        if (measured_from == 0 && now() - start > WARM_UP_SECONDS) {
            measured_from = now();
            cpu_from = cpu();
            frames = 0;
        }
        if (mpv_render_context_update(renderer) & MPV_RENDER_UPDATE_FRAME) {
            mpv_opengl_fbo target = {(int)framebuffer, width, height, 0};
            int flip = 1, block = 0;
            mpv_render_param render[] = {
                {MPV_RENDER_PARAM_OPENGL_FBO, &target},
                {MPV_RENDER_PARAM_FLIP_Y, &flip},
                {MPV_RENDER_PARAM_BLOCK_FOR_TARGET_TIME, &block},
                {0, NULL}};
            mpv_render_context_render(renderer, render);
            glFlush();
            mpv_render_context_report_swap(renderer);
            frames++;
        } else {
            usleep(1000);
        }
    }

    double seconds = now() - measured_from;
    printf("asked %-11s used %-11s %5.1f fps  CPU %5.1f %%  dropped %s\n", argv[2], mpv_get_property_string(mpv, "hwdec-current"),
        frames / seconds, 100 * (cpu() - cpu_from) / seconds, mpv_get_property_string(mpv, "frame-drop-count"));
    mpv_render_context_free(renderer);
    mpv_terminate_destroy(mpv);
    return 0;
}
