#ifndef VHSDECODE_PREVIEW_WORKER_H
#define VHSDECODE_PREVIEW_WORKER_H

#include <stdbool.h>
#include "preview_fp_state.h"

#ifdef _WIN32
#include <windows.h>
#define PREVIEW_EXPORT __declspec(dllexport)
#else
#include <pthread.h>
#define PREVIEW_EXPORT __attribute__((visibility("default")))
#endif

typedef struct {
    bool busy;
    preview_fp_state fp_state;
    void (*job)(void *);
    void *argument;
#ifdef _WIN32
    HANDLE job_ready;
    HANDLE job_done;
    HANDLE thread;
#else
    pthread_mutex_t mutex;
    pthread_cond_t job_ready;
    pthread_cond_t job_done;
    pthread_t thread;
    bool ready;
    bool done;
#endif
} preview_lane;

bool preview_init_lane(preview_lane *lane);
void preview_start_lane(void *context, void (*job)(void *), void *argument);
void preview_wait_lane(void *context);
void preview_poll_lane(preview_lane *lane);
void preview_stop_lane(preview_lane *lane);

#endif
