function(vhsdecode_cuda_fast_convert_pipeline_to_fp32 variable_name)
    set(source_text "${${variable_name}}")

    # cuda-fast owns a single-precision GPU data plane. Keep file/sample
    # positions in size_t/uint64_t, but convert RF samples, line-local
    # coordinates, filters, FFT storage, and CUDA arithmetic to FP32.
    string(REPLACE "cufftDoubleComplex" "cufftComplex" source_text "${source_text}")
    string(REPLACE "cufftDoubleReal" "cufftReal" source_text "${source_text}")
    string(REPLACE "cufftExecD2Z" "cufftExecR2C" source_text "${source_text}")
    string(REPLACE "cufftExecZ2D" "cufftExecC2R" source_text "${source_text}")
    string(REPLACE "cufftExecZ2Z" "cufftExecC2C" source_text "${source_text}")
    string(REPLACE "CUFFT_D2Z" "CUFFT_R2C" source_text "${source_text}")
    string(REPLACE "CUFFT_Z2D" "CUFFT_C2R" source_text "${source_text}")
    string(REPLACE "CUFFT_Z2Z" "CUFFT_C2C" source_text "${source_text}")
    string(REPLACE "double" "float" source_text "${source_text}")

    # MSVC's complex templates require both operands to have the same scalar
    # type. These host-side filter-design expressions inherit unsuffixed
    # literals from the double implementation, so make the FP32 intent
    # explicit after the type conversion.
    string(REPLACE
        "src[lo] * (1.0 - frac) + src[hi] * frac"
        "src[lo] * (1.0f - frac) + src[hi] * frac"
        source_text
        "${source_text}")
    string(REPLACE "std::polar(1.0, theta)" "std::polar(1.0f, theta)" source_text "${source_text}")
    string(REPLACE
        "in.k * std::pow(wo, degree)"
        "in.k * static_cast<float>(std::pow(wo, degree))"
        source_text
        "${source_text}")
    string(REPLACE
        "in.k * std::pow(bw, degree)"
        "in.k * static_cast<float>(std::pow(bw, degree))"
        source_text
        "${source_text}")
    string(REPLACE "(2.0 * c[0])" "(2.0f * c[0])" source_text "${source_text}")
    string(REPLACE
        "const std::vector<float> a{1.0, 1.0 / (Ap * q_value), 1.0};"
        "const std::vector<float> a{1.0f, 1.0f / (Ap * q_value), 1.0f};"
        source_text
        "${source_text}")
    string(REPLACE
        "const std::complex<float> fs2{2.0 * fs, 0.0};"
        "const std::complex<float> fs2{2.0f * fs, 0.0f};"
        source_text
        "${source_text}")
    string(REPLACE
        "std::max(1.0, interlaced_detected)"
        "std::max(1.0f, interlaced_detected)"
        source_text
        "${source_text}")

    # Wall-clock reporting is control-plane data and should not lose range or
    # resolution merely because the signal data plane is single precision.
    string(REPLACE
        "std::chrono::duration<float>"
        "std::chrono::duration<double>"
        source_text
        "${source_text}")
    set(${variable_name} "${source_text}" PARENT_SCOPE)
endfunction()

function(vhsdecode_cuda_fast_generate_fp32_source output_path input_path)
    file(READ "${input_path}" generated_source)
    vhsdecode_cuda_fast_convert_pipeline_to_fp32(generated_source)
    file(WRITE "${output_path}" "${generated_source}")
endfunction()

function(vhsdecode_cuda_fast_protect_fm_filter_design variable_name)
    set(source_text "${${variable_name}}")
    set(first_kernel_marker "__global__ void k_copy_and_pad")
    set(init_marker "bool FMDemodState::init")
    set(destroy_marker "void FMDemodState::destroy")
    string(FIND "${source_text}" "${first_kernel_marker}" first_kernel_index)
    string(FIND "${source_text}" "${init_marker}" init_index)
    string(FIND "${source_text}" "${destroy_marker}" destroy_index)
    if(first_kernel_index EQUAL -1 OR init_index EQUAL -1 OR destroy_index EQUAL -1)
        message(FATAL_ERROR "Pinned cuVHS FM source no longer has the expected precision boundaries")
    endif()

    string(SUBSTRING "${source_text}" 0 ${first_kernel_index} design_prefix)
    math(EXPR kernel_length "${init_index} - ${first_kernel_index}")
    string(SUBSTRING "${source_text}" ${first_kernel_index} ${kernel_length} gpu_kernels)
    math(EXPR init_length "${destroy_index} - ${init_index}")
    string(SUBSTRING "${source_text}" ${init_index} ${init_length} init_source)
    string(SUBSTRING "${source_text}" ${destroy_index} -1 remaining_source)

    # The high-order Butterworth/ZPK coefficient construction is numerically
    # ill-conditioned in FP32. Keep only this one-time host-side design in
    # double, then explicitly quantize the finished arrays for the GPU.
    string(REPLACE "double" "VHSDECODE_CUDA_FAST_FILTER_FP64" design_prefix "${design_prefix}")
    string(REPLACE
        "cufftDoubleComplex"
        "VHSDECODE_CUDA_FAST_CUFFT_COMPLEX"
        init_source
        "${init_source}")
    string(REPLACE "double" "VHSDECODE_CUDA_FAST_FILTER_FP64" init_source "${init_source}")
    string(REPLACE
        "VHSDECODE_CUDA_FAST_CUFFT_COMPLEX"
        "cufftDoubleComplex"
        init_source
        "${init_source}")

    set(${variable_name}
        "${design_prefix}${gpu_kernels}${init_source}${remaining_source}"
        PARENT_SCOPE)
endfunction()

function(vhsdecode_cuda_fast_finish_fm_mixed_precision variable_name)
    set(source_text "${${variable_name}}")
    string(REPLACE
        "VHSDECODE_CUDA_FAST_FILTER_FP64"
        "double"
        source_text
        "${source_text}")
    string(REPLACE
        "std::polar(1.0f, theta)"
        "std::polar(1.0, theta)"
        source_text
        "${source_text}")
    string(REPLACE
        "in.k * static_cast<float>(std::pow(wo, degree))"
        "in.k * std::pow(wo, degree)"
        source_text
        "${source_text}")
    string(REPLACE
        "in.k * static_cast<float>(std::pow(bw, degree))"
        "in.k * std::pow(bw, degree)"
        source_text
        "${source_text}")

    set(env_coefficients [=[    first_order_lowpass_coeffs(fs, 700000.0, env_b0, env_b1, env_a1, env_zi);]=])
    string(FIND "${source_text}" "${env_coefficients}" env_coefficients_index)
    if(env_coefficients_index EQUAL -1)
        message(FATAL_ERROR "Pinned cuVHS FM init no longer has the expected envelope coefficient call")
    endif()
    string(REPLACE
        "${env_coefficients}"
        [=[    double env_b0_fp64 = 0.0;
    double env_b1_fp64 = 0.0;
    double env_a1_fp64 = 0.0;
    double env_zi_fp64 = 0.0;
    first_order_lowpass_coeffs(
        fs, 700000.0, env_b0_fp64, env_b1_fp64, env_a1_fp64, env_zi_fp64);
    env_b0 = static_cast<float>(env_b0_fp64);
    env_b1 = static_cast<float>(env_b1_fp64);
    env_a1 = static_cast<float>(env_a1_fp64);
    env_zi = static_cast<float>(env_zi_fp64);]=]
        source_text
        "${source_text}")

    set(filter_upload [=[    cudaMalloc(&d_rf_filter, freq_bins * sizeof(double));
    cudaMemcpy(d_rf_filter, h_rf.data(), freq_bins * sizeof(double), cudaMemcpyHostToDevice);
    cudaMalloc(&d_env_rf_filter, env_freq_bins * sizeof(double));
    cudaMemcpy(d_env_rf_filter, env_h_rf.data(), env_freq_bins * sizeof(double), cudaMemcpyHostToDevice);
    cudaMalloc(&d_burst_filter, env_freq_bins * sizeof(double));
    cudaMemcpy(d_burst_filter, h_burst.data(), env_freq_bins * sizeof(double), cudaMemcpyHostToDevice);]=])
    string(FIND "${source_text}" "${filter_upload}" filter_upload_index)
    if(filter_upload_index EQUAL -1)
        message(FATAL_ERROR "Pinned cuVHS FM init no longer has the expected filter upload block")
    endif()
    string(REPLACE
        "${filter_upload}"
        [=[    const std::vector<float> h_rf_fp32(h_rf.begin(), h_rf.end());
    const std::vector<float> env_h_rf_fp32(env_h_rf.begin(), env_h_rf.end());
    const std::vector<float> h_burst_fp32(h_burst.begin(), h_burst.end());
    cudaMalloc(&d_rf_filter, freq_bins * sizeof(float));
    cudaMemcpy(d_rf_filter, h_rf_fp32.data(), freq_bins * sizeof(float), cudaMemcpyHostToDevice);
    cudaMalloc(&d_env_rf_filter, env_freq_bins * sizeof(float));
    cudaMemcpy(d_env_rf_filter, env_h_rf_fp32.data(), env_freq_bins * sizeof(float), cudaMemcpyHostToDevice);
    cudaMalloc(&d_burst_filter, env_freq_bins * sizeof(float));
    cudaMemcpy(d_burst_filter, h_burst_fp32.data(), env_freq_bins * sizeof(float), cudaMemcpyHostToDevice);]=]
        source_text
        "${source_text}")

    string(REPLACE
        "(size_t)max_batch * (spf + 12) * sizeof(double)"
        "(size_t)max_batch * (spf + 12) * sizeof(float)"
        source_text
        "${source_text}")
    string(REPLACE
        "(size_t)max_batch * fs * sizeof(double)"
        "(size_t)max_batch * fs * sizeof(float)"
        source_text
        "${source_text}")
    string(REPLACE
        "(size_t)max_batch * env_fft_size * sizeof(double)"
        "(size_t)max_batch * env_fft_size * sizeof(float)"
        source_text
        "${source_text}")

    # cuda-fast never enters the host K4 source-reconstruction fallback. Its
    # legacy helpers are tied to double host buffers, so omit their definitions
    # instead of retaining a second full CPU signal path in this backend.
    set(cpu_burst_marker "bool demod_burst_cpu(const float* raw,")
    string(FIND "${source_text}" "${cpu_burst_marker}" cpu_burst_index)
    if(cpu_burst_index EQUAL -1)
        message(FATAL_ERROR "Pinned cuVHS FM source no longer has the expected CPU burst fallback")
    endif()
    string(SUBSTRING "${source_text}" 0 ${cpu_burst_index} gpu_source)
    string(SUBSTRING "${source_text}" ${cpu_burst_index} -1 cpu_burst_source)
    set(source_text "${gpu_source}#if 0  // cuda-fast has no host K4 fallback\n${cpu_burst_source}\n#endif\n")
    set(${variable_name} "${source_text}" PARENT_SCOPE)
endfunction()

function(vhsdecode_cuda_fast_protect_chroma_filter_design variable_name)
    set(source_text "${${variable_name}}")

    # The high-order ZPK construction is numerically ill-conditioned in FP32,
    # just like the FM filter design.  Keep only its small, one-time host-side
    # calculation in double.  Geometry, level adjustment, debug helpers, GPU
    # buffers, kernels, and FFTs remain FP32.
    set(type_start_marker "static const double PI_LOCAL")
    set(type_end_marker "static int next_pow2")
    string(FIND "${source_text}" "${type_start_marker}" type_start_index)
    string(FIND "${source_text}" "${type_end_marker}" type_end_index)
    if(type_start_index EQUAL -1 OR type_end_index EQUAL -1 OR type_end_index LESS_EQUAL type_start_index)
        message(FATAL_ERROR "Pinned cuVHS chroma source no longer has the expected filter type boundary")
    endif()
    string(SUBSTRING "${source_text}" 0 ${type_start_index} before_types)
    math(EXPR type_length "${type_end_index} - ${type_start_index}")
    string(SUBSTRING "${source_text}" ${type_start_index} ${type_length} filter_types)
    string(SUBSTRING "${source_text}" ${type_end_index} -1 after_types)
    string(REPLACE "double" "VHSDECODE_CUDA_FAST_CHROMA_FILTER_FP64" filter_types "${filter_types}")
    set(source_text "${before_types}${filter_types}${after_types}")

    set(design_start_marker "static DigitalZpkLocal buttap_zpk_local")
    set(design_end_marker "// Butterworth BPF magnitude")
    string(FIND "${source_text}" "${design_start_marker}" design_start_index)
    string(FIND "${source_text}" "${design_end_marker}" design_end_index)
    if(design_start_index EQUAL -1 OR design_end_index EQUAL -1 OR design_end_index LESS_EQUAL design_start_index)
        message(FATAL_ERROR "Pinned cuVHS chroma source no longer has the expected filter design boundary")
    endif()
    string(SUBSTRING "${source_text}" 0 ${design_start_index} before_design)
    math(EXPR design_length "${design_end_index} - ${design_start_index}")
    string(SUBSTRING "${source_text}" ${design_start_index} ${design_length} filter_design)
    string(SUBSTRING "${source_text}" ${design_end_index} -1 after_design)
    string(REPLACE "double" "VHSDECODE_CUDA_FAST_CHROMA_FILTER_FP64" filter_design "${filter_design}")
    set(${variable_name} "${before_design}${filter_design}${after_design}" PARENT_SCOPE)
endfunction()

function(vhsdecode_cuda_fast_finish_chroma_mixed_precision variable_name)
    set(source_text "${${variable_name}}")
    string(REPLACE
        "VHSDECODE_CUDA_FAST_CHROMA_FILTER_FP64"
        "double"
        source_text
        "${source_text}")
    string(REPLACE
        "std::polar(1.0f, theta)"
        "std::polar(1.0, theta)"
        source_text
        "${source_text}")
    string(REPLACE
        "in.k * static_cast<float>(std::pow(bw, degree))"
        "in.k * std::pow(bw, degree)"
        source_text
        "${source_text}")
    set(${variable_name} "${source_text}" PARENT_SCOPE)
endfunction()
