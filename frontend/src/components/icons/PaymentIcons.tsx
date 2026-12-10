import { type SVGProps } from "react";

interface PaymentIconProps extends SVGProps<SVGSVGElement> {
  size?: number;
}

export function VnPayIcon(props: PaymentIconProps) {
  const { size = 24, ...rest } = props;
  return (
    <svg
      viewBox="0 0 24 24"
      width={size}
      height={size}
      fill="none"
      xmlns="http://www.w3.org/2000/svg"
      {...rest}
      aria-hidden="true"
      focusable="false"
    >
      <rect width="24" height="24" rx="4" fill="#1E3A8A" />
      <text
        x="12"
        y="16.5"
        textAnchor="middle"
        fontFamily="system-ui, sans-serif"
        fontSize="10"
        fontWeight="bold"
        fill="white"
      >
        VNPAY
      </text>
    </svg>
  );
}

export function MoMoIcon(props: PaymentIconProps) {
  const { size = 24, ...rest } = props;
  return (
    <svg
      viewBox="0 0 24 24"
      width={size}
      height={size}
      fill="none"
      xmlns="http://www.w3.org/2000/svg"
      {...rest}
      aria-hidden="true"
      focusable="false"
    >
      <rect width="24" height="24" rx="4" fill="#BE185D" />
      <path
        d="M7 12C7 9.79 8.79 8 11 8H13C15.21 8 17 9.79 17 12V16C17 18.21 15.21 20 13 20H11C8.79 20 7 18.21 7 16V12Z"
        stroke="white"
        strokeWidth="2"
        strokeLinecap="round"
        strokeLinejoin="round"
      />
      <path
        d="M11 10V14M9 12H15"
        stroke="white"
        strokeWidth="1.5"
        strokeLinecap="round"
      />
    </svg>
  );
}
