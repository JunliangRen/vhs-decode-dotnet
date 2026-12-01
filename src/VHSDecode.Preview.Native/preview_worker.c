#include "preview_worker.h"

#ifdef _WIN32

static DWORD WINAPI preview_run_lane(LPVOID context) {
    preview_lane *lane = context;
    while (WaitForSingleObject(lane->job_ready, INFINITE) == WAIT_OBJECT_0) {
        if (!lane->job) break;
        preview_fp_set(lane->fp_state);
        lane->job(lane->argument);
        SetEvent(lane->job_done);
    }
    return 0;
}

bool preview_init_lane(preview_lane *lane) {
    lane->job_ready = CreateEventW(NULL, FALSE, FALSE, NULL);
    lane->job_done = CreateEventW(NULL, FALSE, FALSE, NULL);
    if (lane->job_ready && lane->job_done)
        lane->thread = CreateThread(NULL, 0, preview_run_lane, lane, 0, NULL);
    if (lane->thread) return true;
    if (lane->job_ready) CloseHandle(lane->job_ready);
    if (lane->job_done) CloseHandle(lane->job_done);
    return false;
}

void preview_start_lane(void *context, void (*job)(void *), void *argument) {
    preview_lane *lane = context;
    lane->busy = true;
    lane->fp_state = preview_fp_get();
    lane->job = job;
    lane->argument = argument;
    SetEvent(lane->job_ready);
}

void preview_wait_lane(void *context) {
    preview_lane *lane = context;
    WaitForSingleObject(lane->job_done, INFINITE);
    lane->busy = false;
}

void preview_poll_lane(preview_lane *lane) {
    if (lane->busy && WaitForSingleObject(lane->job_done, 0) == WAIT_OBJECT_0)
        lane->busy = false;
}

void preview_stop_lane(preview_lane *lane) {
    lane->job = NULL;
    SetEvent(lane->job_ready);
    WaitForSingleObject(lane->thread, INFINITE);
    CloseHandle(lane->thread);
    CloseHandle(lane->job_ready);
    CloseHandle(lane->job_done);
}

#else

static void *preview_run_lane(void *context) {
    preview_lane *lane = context;
    pthread_mutex_lock(&lane->mutex);
    for (;;) {
        while (!lane->ready)
            pthread_cond_wait(&lane->job_ready, &lane->mutex);
        lane->ready = false;
        void (*job)(void *) = lane->job;
        if (!job) break;
        void *argument = lane->argument;
        preview_fp_state fp_state = lane->fp_state;
        pthread_mutex_unlock(&lane->mutex);

        preview_fp_set(fp_state);
        job(argument);

        pthread_mutex_lock(&lane->mutex);
        lane->done = true;
        pthread_cond_signal(&lane->job_done);
    }
    pthread_mutex_unlock(&lane->mutex);
    return NULL;
}

bool preview_init_lane(preview_lane *lane) {
    if (pthread_mutex_init(&lane->mutex, NULL) != 0) return false;
    if (pthread_cond_init(&lane->job_ready, NULL) == 0) {
        if (pthread_cond_init(&lane->job_done, NULL) == 0) {
            if (pthread_create(&lane->thread, NULL, preview_run_lane, lane) == 0)
                return true;
            pthread_cond_destroy(&lane->job_done);
        }
        pthread_cond_destroy(&lane->job_ready);
    }
    pthread_mutex_destroy(&lane->mutex);
    return false;
}

void preview_start_lane(void *context, void (*job)(void *), void *argument) {
    preview_lane *lane = context;
    lane->busy = true;
    preview_fp_state fp_state = preview_fp_get();
    pthread_mutex_lock(&lane->mutex);
    lane->fp_state = fp_state;
    lane->job = job;
    lane->argument = argument;
    lane->ready = true;
    pthread_cond_signal(&lane->job_ready);
    pthread_mutex_unlock(&lane->mutex);
}

void preview_wait_lane(void *context) {
    preview_lane *lane = context;
    pthread_mutex_lock(&lane->mutex);
    while (!lane->done)
        pthread_cond_wait(&lane->job_done, &lane->mutex);
    lane->done = false;
    pthread_mutex_unlock(&lane->mutex);
    lane->busy = false;
}

void preview_poll_lane(preview_lane *lane) {
    if (!lane->busy || pthread_mutex_trylock(&lane->mutex) != 0) return;
    if (lane->done) {
        lane->done = false;
        lane->busy = false;
    }
    pthread_mutex_unlock(&lane->mutex);
}

void preview_stop_lane(preview_lane *lane) {
    pthread_mutex_lock(&lane->mutex);
    lane->job = NULL;
    lane->ready = true;
    pthread_cond_signal(&lane->job_ready);
    pthread_mutex_unlock(&lane->mutex);
    pthread_join(lane->thread, NULL);
    pthread_cond_destroy(&lane->job_done);
    pthread_cond_destroy(&lane->job_ready);
    pthread_mutex_destroy(&lane->mutex);
}

#endif
