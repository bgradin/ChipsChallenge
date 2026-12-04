/* The program N64.Runtime boots: a translated Win16 task. The boot record's data is the task image
 * (NeTaskImageWriter format) and its code the translated MIPS blocks (Win16MipsProgramGenerator). */

extern u32 n64_code_base; /* blocks.S: start of the translated code */

/* Called for Win32 services that are not implemented yet; see the generated stubs. */
void n64_unimplemented(const char *name)
{
    hal_log("unimplemented: ");
    hal_log(name);
    hal_log("\n");
}

int n64_app_main(const N64App *app)
{
    hal_log("Win16 task\n");
    /* The desktop reads its presentation profile from the ROM file system, which is ready by now. */
    desktop_init(app->screen, app->width, app->height);
    n64_audio_init();
    n64_save_load();
    n64_code_base = (u32)app->code;
    return __win16_package_bootstrap(app->data, app->dataLength, app->code, app->codeLength);
}
