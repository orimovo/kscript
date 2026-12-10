SECTIONS {
  PROVIDE_HIDDEN(ks_hydrated_start = ADDR(.hydrated));
  PROVIDE_HIDDEN(ks_hydrated_end = ADDR(.hydrated) + SIZEOF(.hydrated));
}
INSERT AFTER .bss;
