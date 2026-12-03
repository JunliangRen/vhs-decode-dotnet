set(CUVHS_SERIAL_BURST_DC_KERNEL [=[__global__ void k_roll_and_remove_dc(
    const float* __restrict__ src,
    float* __restrict__ dst,
    int spf,
    int total_fields,
    int roll_shift)
{
    const int field = blockIdx.x;
    if (field >= total_fields) return;

    __shared__ float mean_value;
    if (threadIdx.x == 0) {
        float sum = 0.0;
        const float* field_src = src + static_cast<size_t>(field) * spf;
        for (int i = 0; i < spf; ++i) sum += field_src[i];
        mean_value = sum / static_cast<float>(spf);
    }
    __syncthreads();

    const float* field_src = src + static_cast<size_t>(field) * spf;
    float* field_dst = dst + static_cast<size_t>(field) * spf;
    for (int i = threadIdx.x; i < spf; i += blockDim.x) {
        int src_idx = i - roll_shift;
        while (src_idx < 0) src_idx += spf;
        while (src_idx >= spf) src_idx -= spf;
        field_dst[i] = (field_src[src_idx] - mean_value) / 256.0;
    }
}]=])
string(FIND
    "${CUVHS_FM_DEMOD_SOURCE}"
    "${CUVHS_SERIAL_BURST_DC_KERNEL}"
    CUVHS_SERIAL_BURST_DC_KERNEL_INDEX)
if(CUVHS_SERIAL_BURST_DC_KERNEL_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS FM source no longer has the expected serial burst DC kernel")
endif()
string(REPLACE
    "${CUVHS_SERIAL_BURST_DC_KERNEL}"
    [=[__global__ void k_roll_and_remove_dc_serial(
    const float* __restrict__ src,
    float* __restrict__ dst,
    int spf,
    int total_fields,
    int roll_shift)
{
    const int field = blockIdx.x;
    if (field >= total_fields) return;

    __shared__ float mean_value;
    if (threadIdx.x == 0) {
        float sum = 0.0f;
        const float* field_src = src + static_cast<size_t>(field) * spf;
        for (int i = 0; i < spf; ++i) sum += field_src[i];
        mean_value = sum / static_cast<float>(spf);
    }
    __syncthreads();

    const float* field_src = src + static_cast<size_t>(field) * spf;
    float* field_dst = dst + static_cast<size_t>(field) * spf;
    for (int i = threadIdx.x; i < spf; i += blockDim.x) {
        int src_idx = i - roll_shift;
        while (src_idx < 0) src_idx += spf;
        while (src_idx >= spf) src_idx -= spf;
        field_dst[i] = (field_src[src_idx] - mean_value) / 256.0f;
    }
}

__global__ void k_compute_field_mean_parallel(
    const float* __restrict__ src,
    float* __restrict__ means,
    int spf,
    int total_fields)
{
    const int field = blockIdx.x;
    if (field >= total_fields) return;
    __shared__ double partial[256];
    const float* field_src = src + static_cast<size_t>(field) * spf;
    double sum = 0.0;
    for (int sample = threadIdx.x; sample < spf; sample += blockDim.x) {
        sum += static_cast<double>(field_src[sample]);
    }
    partial[threadIdx.x] = sum;
    __syncthreads();
    for (int stride = blockDim.x / 2; stride > 0; stride >>= 1) {
        if (threadIdx.x < stride) partial[threadIdx.x] += partial[threadIdx.x + stride];
        __syncthreads();
    }
    if (threadIdx.x == 0) {
        means[field] = static_cast<float>(partial[0] / static_cast<double>(spf));
    }
}

__global__ void k_roll_and_remove_dc_parallel(
    const float* __restrict__ src,
    float* __restrict__ dst,
    const float* __restrict__ means,
    int spf,
    int total_fields,
    int roll_shift)
{
    const int index = blockIdx.x * blockDim.x + threadIdx.x;
    const int total = total_fields * spf;
    if (index >= total) return;
    const int field = index / spf;
    const int sample = index - field * spf;
    int source_sample = sample - roll_shift;
    if (source_sample < 0) source_sample += spf;
    const size_t field_offset = static_cast<size_t>(field) * spf;
    dst[index] = (src[field_offset + source_sample] - means[field]) / 256.0f;
}]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

set(CUVHS_SERIAL_BURST_DC_ENV [=[    const char* serial_spikes_env = std::getenv("CUVHS_FORCE_SERIAL_SPIKES");
    const bool force_serial_spikes = serial_spikes_env != nullptr &&
        serial_spikes_env[0] != '\0' && serial_spikes_env[0] != '0';]=])
string(FIND
    "${CUVHS_FM_DEMOD_SOURCE}"
    "${CUVHS_SERIAL_BURST_DC_ENV}"
    CUVHS_SERIAL_BURST_DC_ENV_INDEX)
if(CUVHS_SERIAL_BURST_DC_ENV_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS FM source no longer has the expected timing environment block")
endif()
string(REPLACE
    "${CUVHS_SERIAL_BURST_DC_ENV}"
    [=[    const char* serial_spikes_env = std::getenv("CUVHS_FORCE_SERIAL_SPIKES");
    const bool force_serial_spikes = serial_spikes_env != nullptr &&
        serial_spikes_env[0] != '\0' && serial_spikes_env[0] != '0';
    const char* serial_burst_dc_env = std::getenv("CUVHS_FORCE_SERIAL_BURST_DC");
    const bool force_serial_burst_dc = serial_burst_dc_env != nullptr &&
        serial_burst_dc_env[0] != '\0' && serial_burst_dc_env[0] != '0';]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

set(CUVHS_SERIAL_BURST_DC_LAUNCH [=[        {
            int roll_shift = static_cast<int>(5.0 * (fmt.sample_rate / 40.0e6));
            k_roll_and_remove_dc<<<num_fields, 256>>>(
                state.d_env_filtered, d_demod_burst, spf, num_fields, roll_shift);
        }]=])
string(FIND
    "${CUVHS_FM_DEMOD_SOURCE}"
    "${CUVHS_SERIAL_BURST_DC_LAUNCH}"
    CUVHS_SERIAL_BURST_DC_LAUNCH_INDEX)
if(CUVHS_SERIAL_BURST_DC_LAUNCH_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS FM source no longer has the expected burst DC launch")
endif()
string(REPLACE
    "${CUVHS_SERIAL_BURST_DC_LAUNCH}"
    [=[        {
            const int roll_shift = static_cast<int>(5.0 * (fmt.sample_rate / 40.0e6));
            if (force_serial_burst_dc) {
                k_roll_and_remove_dc_serial<<<num_fields, 256>>>(
                    state.d_env_filtered, d_demod_burst, spf, num_fields, roll_shift);
            } else {
                k_compute_field_mean_parallel<<<num_fields, 256>>>(
                    state.d_env_filtered, state.d_angle_work, spf, num_fields);
                const int total = num_fields * spf;
                const int blocks = (total + T - 1) / T;
                k_roll_and_remove_dc_parallel<<<blocks, T>>>(
                    state.d_env_filtered,
                    d_demod_burst,
                    state.d_angle_work,
                    spf,
                    num_fields,
                    roll_shift);
            }
        }]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
file(WRITE
    "${CUVHS_GENERATED_DIR}/fm_demod.cu"
    "${CUVHS_FM_DEMOD_SOURCE}")
