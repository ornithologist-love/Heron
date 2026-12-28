//! Small versioned C ABI. Rust owns the result until the caller frees it.

use crate::{HighlightSpan, MAX_HIGHLIGHT_BYTES, canonical_language, highlight, language_for_path};
use std::{panic::catch_unwind, ptr, slice, str};

#[unsafe(no_mangle)]
pub extern "C" fn heron_syntax_abi() -> u32 {
    1
}

/// # Safety
/// `input` must be readable for `len` bytes when non-null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn heron_syntax_supports(input: *const u8, len: usize) -> u32 {
    if input.is_null() || len == 0 || len > 32 {
        return 0;
    }
    let bytes = unsafe { slice::from_raw_parts(input, len) };
    str::from_utf8(bytes)
        .ok()
        .and_then(canonical_language)
        .is_some() as u32
}

/// # Safety
/// `input` and `output` must be valid for their declared lengths and not overlap.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn heron_syntax_language_for_path(
    input: *const u8,
    len: usize,
    output: *mut u8,
    capacity: usize,
) -> usize {
    if input.is_null() || output.is_null() || len == 0 || len > 4096 {
        return 0;
    }
    let result = catch_unwind(|| {
        let path = str::from_utf8(unsafe { slice::from_raw_parts(input, len) }).ok()?;
        language_for_path(path)
    });
    let Ok(Some(language)) = result else {
        return 0;
    };
    if language.len() > capacity {
        return 0;
    }
    unsafe { ptr::copy_nonoverlapping(language.as_ptr(), output, language.len()) };
    language.len()
}

/// Returns null on failure; for a valid empty result the count is zero and the pointer is non-null.
///
/// # Safety
/// Input pointers must be valid for their declared lengths. `count` must be writable.
/// A non-null result must be released once with `heron_syntax_free` and the returned count.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn heron_syntax_highlight(
    language: *const u8,
    language_len: usize,
    source: *const u8,
    source_len: usize,
    count: *mut usize,
) -> *mut HighlightSpan {
    if count.is_null() {
        return ptr::null_mut();
    }
    unsafe { count.write(0) };
    if language.is_null()
        || source.is_null()
        || language_len == 0
        || language_len > 32
        || source_len > MAX_HIGHLIGHT_BYTES
    {
        return ptr::null_mut();
    }
    let result = catch_unwind(|| {
        let language =
            str::from_utf8(unsafe { slice::from_raw_parts(language, language_len) }).ok()?;
        let source = str::from_utf8(unsafe { slice::from_raw_parts(source, source_len) }).ok()?;
        Some(highlight(language, source)?.into_boxed_slice())
    });
    match result {
        Ok(Some(spans)) => {
            unsafe { count.write(spans.len()) };
            Box::into_raw(spans).cast::<HighlightSpan>()
        }
        _ => ptr::null_mut(),
    }
}

/// # Safety
/// `data` and `count` are the unchanged result pair from `heron_syntax_highlight`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn heron_syntax_free(data: *mut HighlightSpan, count: usize) {
    if !data.is_null() {
        unsafe { drop(Box::from_raw(ptr::slice_from_raw_parts_mut(data, count))) };
    }
}
