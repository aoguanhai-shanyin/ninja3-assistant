#include <windows.h>
#include <stdio.h>
#include <string.h>

int main(int argc, char **argv) {
    if (argc != 7 || strcmp(argv[1], "control") || strcmp(argv[2], "--vmindex") ||
        strcmp(argv[3], "1") || strcmp(argv[4], "app") || strcmp(argv[5], "info") ||
        strcmp(argv[6], "--installed"))
        return 1;
    char channel[256];
    DWORD length = GetEnvironmentVariableA("NINJA_TEST_SDK_PACKAGE", channel, ARRAYSIZE(channel));
    const char *package = length > 0 && length < ARRAYSIZE(channel)
        ? channel : "com.pandadastudio.ninjamustdie3.mi";
    printf("{\"active\":\"com.mumu.launcher\",\"%s\":{\"version_code\":1}}\n", package);
    return 0;
}
