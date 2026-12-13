#ifndef YMM4_COLOR_TRANSFER_FUNCTIONS
#define YMM4_COLOR_TRANSFER_FUNCTIONS

// 伝達関数の 1 チャンネル分を変換します。光の単位、RGB 行列、アルファは呼び出し側で扱います。
// 規格の区分式と拡張符号値の演算順を維持し、途中の float の丸めを明示します。

float cm_scalar_DecodeLinear(float x)
{
    return x;
}

float cm_scalar_EncodeLinear(float x)
{
    return x;
}

float cm_scalar_DecodeSrgb(float x)
{
    precise float cm_v0 = abs(x);
    bool cm_v1 = (cm_v0 <= 0.04045);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = (x / 12.92);
        cm_v2 = cm_v3;
    } else {
        precise float cm_v4 = sign(x);
        precise float cm_v5 = abs(x);
        precise float cm_v6 = (cm_v5 + 0.055);
        precise float cm_v7 = (cm_v6 / 1.055);
        precise float cm_v8 = pow(cm_v7, 2.4);
        precise float cm_v9 = (cm_v4 * cm_v8);
        cm_v2 = cm_v9;
    }
    return cm_v2;
}

float cm_scalar_EncodeSrgb(float x)
{
    precise float cm_v0 = abs(x);
    bool cm_v1 = (cm_v0 <= 0.0031308);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = (12.92 * x);
        cm_v2 = cm_v3;
    } else {
        precise float cm_v4 = sign(x);
        precise float cm_v5 = abs(x);
        precise float cm_v6 = pow(cm_v5, 0.4166666666666667);
        precise float cm_v7 = (1.055 * cm_v6);
        precise float cm_v8 = (cm_v7 - 0.055);
        precise float cm_v9 = (cm_v4 * cm_v8);
        cm_v2 = cm_v9;
    }
    return cm_v2;
}

float cm_scalar_DecodePq(float x)
{
    precise float cm_ax=abs(x);
    [branch] if(cm_ax>=0.0001 && cm_ax<=1.0) {
        uint cm_bits=asuint(x)&0x7fffffffu;
        int cm_e=int((cm_bits>>23u)&255u)-127;
        precise float cm_m=asfloat((cm_bits&0x007fffffu)|0x3f800000u);
        if(cm_m>1.4142135623730951) {cm_m*=0.5;cm_e++;}
        precise float cm_z=(cm_m-1.0)/(cm_m+1.0);
        precise float cm_z2=cm_z*cm_z;
        precise float cm_log=2.0*cm_z*(1.0+cm_z2*(1.0/3.0+cm_z2*(1.0/5.0+cm_z2*(1.0/7.0+cm_z2*(1.0/9.0+cm_z2/11.0)))))+cm_e*0.6931471805599453;
        precise float cm_r=cm_log*(32.0/2523.0);
        precise float cm_u=cm_r*(1.0+cm_r*(0.5+cm_r*(1.0/6.0+cm_r*(1.0/24.0+cm_r*(1.0/120.0+cm_r/720.0)))));
        precise float cm_q=max(0.0,0.1640625+cm_u)/(0.1640625-18.6875*cm_u);
        precise float cm_q2=cm_q*cm_q;
        precise float cm_q6=(cm_q2*cm_q2)*cm_q2;
        return sign(x)*10000.0*cm_q6*pow(cm_q,362.0/1305.0);
    }
    bool cm_v0 = (x == 0.0);
    precise float cm_v1;
    [branch] if (cm_v0) {
        cm_v1 = 0.0;
    } else {
        precise float cm_v2 = abs(x);
        bool cm_v3 = (cm_v2 > 1.0);
        precise float cm_v4;
        [branch] if (cm_v3) {
            precise float cm_v5 = sign(x);
            precise float cm_v6 = (cm_v5 * 10000.0);
            precise float cm_v7 = abs(x);
            precise float cm_v8 = (cm_v7 - 1.0);
            precise float cm_v9 = (cm_v8 / 0.10466623306274414);
            precise float cm_v10 = (1.0 + cm_v9);
            precise float cm_v11 = (cm_v6 * cm_v10);
            cm_v4 = cm_v11;
        } else {
            precise float cm_v12 = sign(x);
            precise float cm_v13 = (cm_v12 * 10000.0);
            precise float cm_v14 = abs(x);
            precise float cm_v15 = pow(cm_v14, 0.012683313515655966);
            precise float cm_v16 = (cm_v15 - 0.8359375);
            precise float cm_v17 = max(cm_v16, 0.0);
            precise float cm_v18 = abs(x);
            precise float cm_v19 = pow(cm_v18, 0.012683313515655966);
            precise float cm_v20 = (18.6875 * cm_v19);
            precise float cm_v21 = (18.8515625 - cm_v20);
            precise float cm_v22 = (cm_v17 / cm_v21);
            precise float cm_v23 = pow(cm_v22, 6.277394636015326);
            precise float cm_v24 = (cm_v13 * cm_v23);
            cm_v4 = cm_v24;
        }
        cm_v1 = cm_v4;
    }
    return cm_v1;
}

float cm_scalar_EncodePq(float x)
{
    bool cm_v0 = (x == 0.0);
    precise float cm_v1;
    [branch] if (cm_v0) {
        cm_v1 = 0.0;
    } else {
        precise float cm_v2 = abs(x);
        bool cm_v3 = (cm_v2 > 10000.0);
        precise float cm_v4;
        [branch] if (cm_v3) {
            precise float cm_v5 = sign(x);
            precise float cm_v6 = abs(x);
            precise float cm_v7 = (cm_v6 / 10000.0);
            precise float cm_v8 = (cm_v7 - 1.0);
            precise float cm_v9 = (cm_v8 * 0.10466623306274414);
            precise float cm_v10 = (1.0 + cm_v9);
            precise float cm_v11 = (cm_v5 * cm_v10);
            cm_v4 = cm_v11;
        } else {
            precise float cm_v12 = sign(x);
            precise float cm_v13 = abs(x);
            precise float cm_v14 = (cm_v13 / 10000.0);
            precise float cm_v15 = pow(cm_v14, 0.1593017578125);
            precise float cm_v16 = (18.8515625 * cm_v15);
            precise float cm_v17 = (0.8359375 + cm_v16);
            precise float cm_v18 = abs(x);
            precise float cm_v19 = (cm_v18 / 10000.0);
            precise float cm_v20 = pow(cm_v19, 0.1593017578125);
            precise float cm_v21 = (18.6875 * cm_v20);
            precise float cm_v22 = (1.0 + cm_v21);
            precise float cm_v23 = (cm_v17 / cm_v22);
            precise float cm_v24 = pow(cm_v23, 78.84375);
            precise float cm_v25 = (cm_v12 * cm_v24);
            cm_v4 = cm_v25;
        }
        cm_v1 = cm_v4;
    }
    return cm_v1;
}

// 旧 FP16 と同じ PQ 復号を必要とする経路で使います。
float cm_scalar_DecodePqLegacy(float x)
{
    bool cm_v0 = (x == 0.0);
    precise float cm_v1;
    [branch] if (cm_v0) {
        cm_v1 = 0.0;
    } else {
        precise float cm_v2 = abs(x);
        bool cm_v3 = (cm_v2 > 1.0);
        precise float cm_v4;
        [branch] if (cm_v3) {
            precise float cm_v5 = sign(x);
            precise float cm_v6 = (cm_v5 * 10000.0);
            precise float cm_v7 = abs(x);
            precise float cm_v8 = (cm_v7 - 1.0);
            precise float cm_v9 = (cm_v8 / 0.10466623306274414);
            precise float cm_v10 = (1.0 + cm_v9);
            precise float cm_v11 = (cm_v6 * cm_v10);
            cm_v4 = cm_v11;
        } else {
            precise float cm_v12 = sign(x);
            precise float cm_v13 = (cm_v12 * 10000.0);
            precise float cm_v14 = abs(x);
            precise float cm_v15 = pow(cm_v14, 0.012683313515655966);
            precise float cm_v16 = (cm_v15 - 0.8359375);
            precise float cm_v17 = max(cm_v16, 0.0);
            precise float cm_v18 = abs(x);
            precise float cm_v19 = pow(cm_v18, 0.012683313515655966);
            precise float cm_v20 = (18.6875 * cm_v19);
            precise float cm_v21 = (18.8515625 - cm_v20);
            precise float cm_v22 = (cm_v17 / cm_v21);
            precise float cm_v23 = pow(cm_v22, 6.277394636015326);
            precise float cm_v24 = (cm_v13 * cm_v23);
            cm_v4 = cm_v24;
        }
        cm_v1 = cm_v4;
    }
    return cm_v1;
}

float cm_scalar_DecodeHlg(float x)
{
    precise float cm_v0 = abs(x);
    bool cm_v1 = (cm_v0 <= 0.5);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = sign(x);
        precise float cm_v4 = abs(x);
        precise float cm_v5 = (cm_v3 * cm_v4);
        precise float cm_v6 = abs(x);
        precise float cm_v7 = (cm_v5 * cm_v6);
        precise float cm_v8 = (cm_v7 / 3.0);
        cm_v2 = cm_v8;
    } else {
        precise float cm_v9 = abs(x);
        bool cm_v10 = (cm_v9 <= 1.0);
        precise float cm_v11;
        [branch] if (cm_v10) {
            precise float cm_v12 = sign(x);
            precise float cm_v13 = abs(x);
            precise float cm_v14 = (cm_v13 - 0.55991073);
            precise float cm_v15 = (cm_v14 / 0.17883277);
            precise float cm_v16 = exp(cm_v15);
            precise float cm_v17 = (cm_v16 + 0.28466892);
            precise float cm_v18 = (cm_v12 * cm_v17);
            precise float cm_v19 = (cm_v18 / 12.0);
            cm_v11 = cm_v19;
        } else {
            precise float cm_v20 = sign(x);
            precise float cm_v21 = abs(x);
            precise float cm_v22 = (cm_v21 - 1.0);
            precise float cm_v23 = (5.45916508683844 * cm_v22);
            precise float cm_v24 = (1.0000000243666087 + cm_v23);
            precise float cm_v25 = (cm_v20 * cm_v24);
            cm_v11 = cm_v25;
        }
        cm_v2 = cm_v11;
    }
    return cm_v2;
}

float cm_scalar_EncodeHlg(float x)
{
    precise float cm_v0 = abs(x);
    bool cm_v1 = (cm_v0 <= 0.08333333333333333);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = sign(x);
        precise float cm_v4 = abs(x);
        precise float cm_v5 = (3.0 * cm_v4);
        precise float cm_v6 = sqrt(cm_v5);
        precise float cm_v7 = (cm_v3 * cm_v6);
        cm_v2 = cm_v7;
    } else {
        precise float cm_v8 = abs(x);
        bool cm_v9 = (cm_v8 <= 1.0000000243666087);
        precise float cm_v10;
        [branch] if (cm_v9) {
            precise float cm_v11 = sign(x);
            precise float cm_v12 = abs(x);
            precise float cm_v13 = (12.0 * cm_v12);
            precise float cm_v14 = (cm_v13 - 0.28466892);
            precise float cm_v15 = log(cm_v14);
            precise float cm_v16 = (0.17883277 * cm_v15);
            precise float cm_v17 = (cm_v16 + 0.55991073);
            precise float cm_v18 = (cm_v11 * cm_v17);
            cm_v10 = cm_v18;
        } else {
            precise float cm_v19 = sign(x);
            precise float cm_v20 = abs(x);
            precise float cm_v21 = (cm_v20 - 1.0000000243666087);
            precise float cm_v22 = (cm_v21 / 5.45916508683844);
            precise float cm_v23 = (1.0 + cm_v22);
            precise float cm_v24 = (cm_v19 * cm_v23);
            cm_v10 = cm_v24;
        }
        cm_v2 = cm_v10;
    }
    return cm_v2;
}

float cm_scalar_DecodeBt709(float x)
{
    precise float cm_v0 = abs(x);
    bool cm_v1 = (cm_v0 < 0.081);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = (x / 4.5);
        cm_v2 = cm_v3;
    } else {
        precise float cm_v4 = sign(x);
        precise float cm_v5 = abs(x);
        precise float cm_v6 = (cm_v5 + 0.099);
        precise float cm_v7 = (cm_v6 / 1.099);
        precise float cm_v8 = pow(cm_v7, 2.2222222222222223);
        precise float cm_v9 = (cm_v4 * cm_v8);
        cm_v2 = cm_v9;
    }
    return cm_v2;
}

float cm_scalar_EncodeBt709(float x)
{
    precise float cm_v0 = abs(x);
    bool cm_v1 = (cm_v0 < 0.018);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = (4.5 * x);
        cm_v2 = cm_v3;
    } else {
        precise float cm_v4 = sign(x);
        precise float cm_v5 = abs(x);
        precise float cm_v6 = pow(cm_v5, 0.45);
        precise float cm_v7 = (1.099 * cm_v6);
        precise float cm_v8 = (cm_v7 - 0.099);
        precise float cm_v9 = (cm_v4 * cm_v8);
        cm_v2 = cm_v9;
    }
    return cm_v2;
}

float cm_scalar_DecodeBt709Scene(float x)
{
    precise float cm_v0 = abs(x);
    bool cm_v1 = (cm_v0 < 0.081);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = (x / 4.5);
        cm_v2 = cm_v3;
    } else {
        precise float cm_v4 = sign(x);
        precise float cm_v5 = abs(x);
        precise float cm_v6 = (cm_v5 + 0.099);
        precise float cm_v7 = (cm_v6 / 1.099);
        precise float cm_v8 = pow(cm_v7, 2.2222222222222223);
        precise float cm_v9 = (cm_v4 * cm_v8);
        cm_v2 = cm_v9;
    }
    return cm_v2;
}

float cm_scalar_EncodeBt709Scene(float x)
{
    precise float cm_v0 = abs(x);
    bool cm_v1 = (cm_v0 < 0.018);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = (4.5 * x);
        cm_v2 = cm_v3;
    } else {
        precise float cm_v4 = sign(x);
        precise float cm_v5 = abs(x);
        precise float cm_v6 = pow(cm_v5, 0.45);
        precise float cm_v7 = (1.099 * cm_v6);
        precise float cm_v8 = (cm_v7 - 0.099);
        precise float cm_v9 = (cm_v4 * cm_v8);
        cm_v2 = cm_v9;
    }
    return cm_v2;
}

float cm_scalar_DecodeHlgScene(float x)
{
    precise float cm_v0 = abs(x);
    bool cm_v1 = (cm_v0 <= 0.5);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = sign(x);
        precise float cm_v4 = abs(x);
        precise float cm_v5 = (cm_v3 * cm_v4);
        precise float cm_v6 = abs(x);
        precise float cm_v7 = (cm_v5 * cm_v6);
        precise float cm_v8 = (cm_v7 / 3.0);
        cm_v2 = cm_v8;
    } else {
        precise float cm_v9 = abs(x);
        bool cm_v10 = (cm_v9 <= 1.0);
        precise float cm_v11;
        [branch] if (cm_v10) {
            precise float cm_v12 = sign(x);
            precise float cm_v13 = abs(x);
            precise float cm_v14 = (cm_v13 - 0.55991073);
            precise float cm_v15 = (cm_v14 / 0.17883277);
            precise float cm_v16 = exp(cm_v15);
            precise float cm_v17 = (cm_v16 + 0.28466892);
            precise float cm_v18 = (cm_v12 * cm_v17);
            precise float cm_v19 = (cm_v18 / 12.0);
            cm_v11 = cm_v19;
        } else {
            precise float cm_v20 = sign(x);
            precise float cm_v21 = abs(x);
            precise float cm_v22 = (cm_v21 - 1.0);
            precise float cm_v23 = (5.45916508683844 * cm_v22);
            precise float cm_v24 = (1.0000000243666087 + cm_v23);
            precise float cm_v25 = (cm_v20 * cm_v24);
            cm_v11 = cm_v25;
        }
        cm_v2 = cm_v11;
    }
    return cm_v2;
}

float cm_scalar_EncodeHlgScene(float x)
{
    precise float cm_v0 = abs(x);
    bool cm_v1 = (cm_v0 <= 0.08333333333333333);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = sign(x);
        precise float cm_v4 = abs(x);
        precise float cm_v5 = (3.0 * cm_v4);
        precise float cm_v6 = sqrt(cm_v5);
        precise float cm_v7 = (cm_v3 * cm_v6);
        cm_v2 = cm_v7;
    } else {
        precise float cm_v8 = abs(x);
        bool cm_v9 = (cm_v8 <= 1.0000000243666087);
        precise float cm_v10;
        [branch] if (cm_v9) {
            precise float cm_v11 = sign(x);
            precise float cm_v12 = abs(x);
            precise float cm_v13 = (12.0 * cm_v12);
            precise float cm_v14 = (cm_v13 - 0.28466892);
            precise float cm_v15 = log(cm_v14);
            precise float cm_v16 = (0.17883277 * cm_v15);
            precise float cm_v17 = (cm_v16 + 0.55991073);
            precise float cm_v18 = (cm_v11 * cm_v17);
            cm_v10 = cm_v18;
        } else {
            precise float cm_v19 = sign(x);
            precise float cm_v20 = abs(x);
            precise float cm_v21 = (cm_v20 - 1.0000000243666087);
            precise float cm_v22 = (cm_v21 / 5.45916508683844);
            precise float cm_v23 = (1.0 + cm_v22);
            precise float cm_v24 = (cm_v19 * cm_v23);
            cm_v10 = cm_v24;
        }
        cm_v2 = cm_v10;
    }
    return cm_v2;
}

float cm_scalar_DecodeSonySLog3(float x)
{
    precise float cm_v0 = (x * 1023.0);
    bool cm_v1 = (cm_v0 < 171.2102946929);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = (x * 1023.0);
        precise float cm_v4 = (cm_v3 - 95.0);
        precise float cm_v5 = (cm_v4 * 0.01125);
        precise float cm_v6 = (cm_v5 / 76.21029469289999);
        cm_v2 = cm_v6;
    } else {
        precise float cm_v7 = (x * 1023.0);
        precise float cm_v8 = (cm_v7 - 420.0);
        precise float cm_v9 = (cm_v8 / 261.5);
        precise float cm_v10 = pow(10.0, cm_v9);
        precise float cm_v11 = (0.19 * cm_v10);
        precise float cm_v12 = (cm_v11 - 0.01);
        cm_v2 = cm_v12;
    }
    return cm_v2;
}

float cm_scalar_EncodeSonySLog3(float x)
{
    bool cm_v0 = (x < 0.01125);
    precise float cm_v1;
    [branch] if (cm_v0) {
        precise float cm_v2 = (x * 76.21029469289999);
        precise float cm_v3 = (cm_v2 / 0.01125);
        precise float cm_v4 = (cm_v3 + 95.0);
        precise float cm_v5 = (cm_v4 / 1023.0);
        cm_v1 = cm_v5;
    } else {
        precise float cm_v6 = (x + 0.01);
        precise float cm_v7 = (cm_v6 / 0.19);
        precise float cm_v8 = log10(cm_v7);
        precise float cm_v9 = (261.5 * cm_v8);
        precise float cm_v10 = (420.0 + cm_v9);
        precise float cm_v11 = (cm_v10 / 1023.0);
        cm_v1 = cm_v11;
    }
    return cm_v1;
}

float cm_scalar_DecodeFujifilmFLog2(float x)
{
    bool cm_v0 = (x < 0.100686685370811);
    precise float cm_v1;
    [branch] if (cm_v0) {
        precise float cm_v2 = (x - 0.092864);
        precise float cm_v3 = (cm_v2 / 8.799461);
        cm_v1 = cm_v3;
    } else {
        precise float cm_v4 = (x - 0.384316);
        precise float cm_v5 = (cm_v4 / 0.245281);
        precise float cm_v6 = pow(10.0, cm_v5);
        precise float cm_v7 = (cm_v6 - 0.064829);
        precise float cm_v8 = (cm_v7 / 5.555556);
        cm_v1 = cm_v8;
    }
    return cm_v1;
}

float cm_scalar_EncodeFujifilmFLog2(float x)
{
    bool cm_v0 = (x < 0.000889);
    precise float cm_v1;
    [branch] if (cm_v0) {
        precise float cm_v2 = (8.799461 * x);
        precise float cm_v3 = (cm_v2 + 0.092864);
        cm_v1 = cm_v3;
    } else {
        precise float cm_v4 = (5.555556 * x);
        precise float cm_v5 = (cm_v4 + 0.064829);
        precise float cm_v6 = log10(cm_v5);
        precise float cm_v7 = (0.245281 * cm_v6);
        precise float cm_v8 = (cm_v7 + 0.384316);
        cm_v1 = cm_v8;
    }
    return cm_v1;
}

float cm_scalar_DecodeAppleLog(float x)
{
    bool cm_v0 = (x < 0.0);
    precise float cm_v1;
    [branch] if (cm_v0) {
        cm_v1 = -0.05641088;
    } else {
        bool cm_v2 = (x < 0.20855531595464202);
        precise float cm_v3;
        [branch] if (cm_v2) {
            precise float cm_v4 = (x / 47.28711236);
            precise float cm_v5 = sqrt(cm_v4);
            precise float cm_v6 = (cm_v5 - 0.05641088);
            cm_v3 = cm_v6;
        } else {
            precise float cm_v7 = (x - 0.69336945);
            precise float cm_v8 = (cm_v7 / 0.08550479);
            precise float cm_v9 = exp2(cm_v8);
            precise float cm_v10 = (cm_v9 - 0.00964052);
            cm_v3 = cm_v10;
        }
        cm_v1 = cm_v3;
    }
    return cm_v1;
}

float cm_scalar_EncodeAppleLog(float x)
{
    bool cm_v0 = (x < -0.05641088);
    precise float cm_v1;
    [branch] if (cm_v0) {
        cm_v1 = 0.0;
    } else {
        bool cm_v2 = (x < 0.01);
        precise float cm_v3;
        [branch] if (cm_v2) {
            precise float cm_v4 = (x + 0.05641088);
            precise float cm_v5 = pow(cm_v4, 2.0);
            precise float cm_v6 = (47.28711236 * cm_v5);
            cm_v3 = cm_v6;
        } else {
            precise float cm_v7 = (x + 0.00964052);
            precise float cm_v8 = log2(cm_v7);
            precise float cm_v9 = (0.08550479 * cm_v8);
            precise float cm_v10 = (cm_v9 + 0.69336945);
            cm_v3 = cm_v10;
        }
        cm_v1 = cm_v3;
    }
    return cm_v1;
}

float cm_scalar_DecodeNikonNLog(float x)
{
    precise float cm_v0 = (x * 1023.0);
    bool cm_v1 = (cm_v0 < 452.0);
    precise float cm_v2;
    [branch] if (cm_v1) {
        precise float cm_v3 = (x * 1023.0);
        precise float cm_v4 = (cm_v3 / 650.0);
        precise float cm_v5 = (x * 1023.0);
        precise float cm_v6 = (cm_v5 / 650.0);
        precise float cm_v7 = (cm_v4 * cm_v6);
        precise float cm_v8 = (x * 1023.0);
        precise float cm_v9 = (cm_v8 / 650.0);
        precise float cm_v10 = (cm_v7 * cm_v9);
        precise float cm_v11 = (cm_v10 - 0.0075);
        cm_v2 = cm_v11;
    } else {
        precise float cm_v12 = (x * 1023.0);
        precise float cm_v13 = (cm_v12 - 619.0);
        precise float cm_v14 = (cm_v13 / 150.0);
        precise float cm_v15 = exp(cm_v14);
        cm_v2 = cm_v15;
    }
    return cm_v2;
}

float cm_scalar_EncodeNikonNLog(float x)
{
    bool cm_v0 = (x < 0.328);
    precise float cm_v1;
    [branch] if (cm_v0) {
        precise float cm_v2 = (x + 0.0075);
        precise float cm_v3 = sign(cm_v2);
        precise float cm_v4 = (650.0 * cm_v3);
        precise float cm_v5 = (x + 0.0075);
        precise float cm_v6 = abs(cm_v5);
        precise float cm_v7 = pow(cm_v6, 0.3333333333333333);
        precise float cm_v8 = (cm_v4 * cm_v7);
        precise float cm_v9 = (cm_v8 / 1023.0);
        cm_v1 = cm_v9;
    } else {
        precise float cm_v10 = log(x);
        precise float cm_v11 = (150.0 * cm_v10);
        precise float cm_v12 = (cm_v11 + 619.0);
        precise float cm_v13 = (cm_v12 / 1023.0);
        cm_v1 = cm_v13;
    }
    return cm_v1;
}

float cm_scalar_DecodePanasonicVLog(float x)
{
    bool cm_v0 = (x < 0.181);
    precise float cm_v1;
    [branch] if (cm_v0) {
        precise float cm_v2 = (x - 0.125);
        precise float cm_v3 = (cm_v2 / 5.6);
        cm_v1 = cm_v3;
    } else {
        precise float cm_v4 = (x - 0.598206);
        precise float cm_v5 = (cm_v4 / 0.241514);
        precise float cm_v6 = pow(10.0, cm_v5);
        precise float cm_v7 = (cm_v6 - 0.00873);
        cm_v1 = cm_v7;
    }
    return cm_v1;
}

float cm_scalar_EncodePanasonicVLog(float x)
{
    bool cm_v0 = (x < 0.01);
    precise float cm_v1;
    [branch] if (cm_v0) {
        precise float cm_v2 = (5.6 * x);
        precise float cm_v3 = (cm_v2 + 0.125);
        cm_v1 = cm_v3;
    } else {
        precise float cm_v4 = (x + 0.00873);
        precise float cm_v5 = log10(cm_v4);
        precise float cm_v6 = (0.241514 * cm_v5);
        precise float cm_v7 = (cm_v6 + 0.598206);
        cm_v1 = cm_v7;
    }
    return cm_v1;
}

float cm_scalar_DecodeCanonLog3(float x)
{
    bool cm_v0 = (x < 0.097465473);
    precise float cm_v1;
    [branch] if (cm_v0) {
        precise float cm_v2 = (0.12783901 - x);
        precise float cm_v3 = (cm_v2 / 0.36726845);
        precise float cm_v4 = pow(10.0, cm_v3);
        precise float cm_v5 = (cm_v4 - 1.0);
        precise float cm_v6 = (-cm_v5);
        precise float cm_v7 = (cm_v6 / 14.98325);
        cm_v1 = cm_v7;
    } else {
        bool cm_v8 = (x <= 0.15277891);
        precise float cm_v9;
        [branch] if (cm_v8) {
            precise float cm_v10 = (x - 0.12512219);
            precise float cm_v11 = (cm_v10 / 1.9754798);
            cm_v9 = cm_v11;
        } else {
            precise float cm_v12 = (x - 0.12240537);
            precise float cm_v13 = (cm_v12 / 0.36726845);
            precise float cm_v14 = pow(10.0, cm_v13);
            precise float cm_v15 = (cm_v14 - 1.0);
            precise float cm_v16 = (cm_v15 / 14.98325);
            cm_v9 = cm_v16;
        }
        cm_v1 = cm_v9;
    }
    precise float cm_v17 = (0.9 * cm_v1);
    return cm_v17;
}

float cm_scalar_EncodeCanonLog3(float x)
{
    bool cm_v0 = (x < -0.0126);
    precise float cm_v1;
    [branch] if (cm_v0) {
        precise float cm_v2 = (x / 0.9);
        precise float cm_v3 = (14.98325 * cm_v2);
        precise float cm_v4 = (1.0 - cm_v3);
        precise float cm_v5 = log10(cm_v4);
        precise float cm_v6 = (-0.36726845 * cm_v5);
        precise float cm_v7 = (cm_v6 + 0.12783901);
        cm_v1 = cm_v7;
    } else {
        bool cm_v8 = (x <= 0.0126);
        precise float cm_v9;
        [branch] if (cm_v8) {
            precise float cm_v10 = (x / 0.9);
            precise float cm_v11 = (1.9754798 * cm_v10);
            precise float cm_v12 = (cm_v11 + 0.12512219);
            cm_v9 = cm_v12;
        } else {
            precise float cm_v13 = (x / 0.9);
            precise float cm_v14 = (14.98325 * cm_v13);
            precise float cm_v15 = (cm_v14 + 1.0);
            precise float cm_v16 = log10(cm_v15);
            precise float cm_v17 = (0.36726845 * cm_v16);
            precise float cm_v18 = (cm_v17 + 0.12240537);
            cm_v9 = cm_v18;
        }
        cm_v1 = cm_v9;
    }
    return cm_v1;
}

// ガンマの値を定数バッファーまたは型付きの変換計画から渡します。
float cm_scalar_DecodeGamma(float x, float gamma)
{
    precise float cm_v0 = sign(x);
    precise float cm_v1 = abs(x);
    precise float cm_v2 = pow(cm_v1, gamma);
    precise float cm_v3 = (cm_v0 * cm_v2);
    return cm_v3;
}

float cm_scalar_EncodeGamma(float x, float gamma)
{
    precise float cm_v0 = sign(x);
    precise float cm_v1 = abs(x);
    precise float cm_v2 = (1.0 / gamma);
    precise float cm_v3 = pow(cm_v1, cm_v2);
    precise float cm_v4 = (cm_v0 * cm_v3);
    return cm_v4;
}

float cm_scalar_EncodeGammaExponent(float x, float exponent)
{
    precise float magnitude = pow(abs(x), exponent);
    return sign(x) * magnitude;
}

#endif
