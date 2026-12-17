pub fn add(a: i64, b: i64) -> i64 {
    a + b
}

pub fn sub(a: i64, b: i64) -> i64 {
    a - b
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn adds() {
        assert_eq!(add(2, 2), 4);
    }

    // SAMPLE_FAIL names a test to fail.
    #[test]
    fn subs() {
        if std::env::var("SAMPLE_FAIL").as_deref() == Ok("subs") {
            panic!("asked to fail");
        }
        assert_eq!(sub(2, 2), 0);
    }

    // SAMPLE_FLAKY_FILE makes it fail the first time it runs (the file absent) and pass after.
    #[test]
    fn flaky() {
        if let Ok(f) = std::env::var("SAMPLE_FLAKY_FILE") {
            if !std::path::Path::new(&f).exists() {
                std::fs::write(&f, "ran").unwrap();
                panic!("fails the first time");
            }
        }
    }

    // libtest prints it as `test tests::refuses - should panic ... ok`.
    #[test]
    #[should_panic(expected = "refused")]
    fn refuses() {
        panic!("refused");
    }

    #[test]
    #[ignore = "shows a skip"]
    fn skipped() {}
}
