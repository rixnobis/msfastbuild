#include <stdio.h>
int gen(); int usesgen(); __declspec(dllimport) int fromdll(); int asmuser(); int p1(); int p2(); extern "C" int plainc(void); int same1(); int same2();
int main() { printf("%s %d %d %d %d %d %d %d %d %d\n", GREETING, gen(), usesgen(), fromdll(), asmuser(), p1(), p2(), plainc(), same1(), same2()); return 0; }
