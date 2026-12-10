using SdOct.Core.Processing;

// SpecConvert <vendor .docx> <output .spectrum> [pixels=2048]
// Writes the per-pixel wavelengths of a vendor wavelength polynomial in the LabVIEW ".spectrum" layout.
if (args.Length < 2) { Console.WriteLine("usage: SpecConvert <vendor calibration .docx> <output .spectrum> [pixels]"); return 1; }
int n = args.Length > 2 ? int.Parse(args[2]) : 2048;
var vc = VendorCalibration.Load(args[0]);
if (vc.Kind != VendorCalibrationKind.WavelengthPolynomial) { Console.WriteLine("only a wavelength polynomial can be converted (a k-linear pixel map has no wavelengths)"); return 2; }
var w = vc.WavelengthPerPixel(n);
SpectrumFile.Write(args[1], w);
var back = SpectrumFile.Read(args[1]);
bool inc = Enumerable.Range(1, n - 1).All(i => back[i] > back[i - 1]);
Console.WriteLine($"{vc.Description}\nwrote {args[1]}: {back.Length} lines, {new FileInfo(args[1]).Length} bytes, {back[0]:F6} .. {back[^1]:F6} nm, strictly increasing: {inc}");
Console.WriteLine($"max |written - polynomial| = {Enumerable.Range(0, n).Max(i => Math.Abs(back[i] - w[i])):E2} nm");
return 0;
