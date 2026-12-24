#include <stdio.h>
__declspec(dllimport) int fromdll();
int main() { printf("app2 %d\n", fromdll()); return 0; }
