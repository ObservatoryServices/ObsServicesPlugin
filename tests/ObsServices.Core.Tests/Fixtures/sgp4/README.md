`test_cases.toml` is the SGP4 verification set (Vallado et al., "Revisiting Spacetrack Report #3", AIAA 2006-6753)
as the Rust crate sgp4 2.4.0 carries it (`tests/test_cases.toml`, MIT, see `LICENSE`). States are TEME, km and km/s,
at minutes from each set's epoch, propagated in AFSPC compatibility mode (WGS72).
