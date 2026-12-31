namespace Pel
{
    internal static partial class LiteLoaderSupport
    {
        // Latest build per Minecraft version from the BMCLAPI LiteLoader index.
        // Bytes fetched and checked against the index on 2026-12-07; keep these
        // hashes static. The live mirror index is not part of the trust path.
        private static readonly Info[] Builds =
        {
            new Info("1.5.2", "1.5.2_01", "1.5.2_01", "/1.5.2/liteloader-1.5.2.jar", 47065, "068331de490da2dcabf416d6268251e1041be6d3", "e983307c3dc0a58480a508fd8afde78429d280af701b473d012a989ad89715e8", "net.minecraft:launchwrapper:1.5", "net.sf.jopt-simple:jopt-simple:4.5", "org.ow2.asm:asm-all:4.1"),
            new Info("1.6.2", "1.6.2_04", "1.6.2_04", "/1.6.2/liteloader-1.6.2.jar", 75151, "1d53fc3065a617cf5edbc68b8bd15da97c0dce2f", "7e3f1dd102fba27f82efed7acf63fcde160cbac4ea9014beba7c7cab5d076acd", "net.minecraft:launchwrapper:1.3"),
            new Info("1.6.4", "1.6.4_01", "1.6.4_01", "/1.6.4/liteloader-1.6.4.jar", 86442, "483161433901e1094c7deb8e5460446c3438058e", "64a85150c0bff4ca59da691ec989f0364b856b1ab9fb450864e13b254e69161b", "net.minecraft:launchwrapper:1.8"),
            new Info("1.7.2", "1.7.2_05", "1.7.2_05", "/1.7.2/liteloader-1.7.2.jar", 279127, "f8196218c447dcd9718b371ed747b0783fec92d4", "a0bc8eab102951f6166eaf983a259e3ef637bbf465cc3e77deb41fbaa6f3e060", "net.minecraft:launchwrapper:1.9", "org.ow2.asm:asm-all:4.1"),
            new Info("1.7.10", "1.7.10_04", "1.7.10_04", "/1.7.10/liteloader-1.7.10.jar", 533903, "0b75e409003b6b4954afed9ef673dbdc7da6b734", "a30e91e7abfcf482fd740893a207e2e00eb6a24d3909bfa2939a13b3c1703b7b", "net.minecraft:launchwrapper:1.11", "org.ow2.asm:asm-all:5.0.3"),
            new Info("1.8", "1.8", "1.8", "/1.8/liteloader-1.8.jar", 666286, "02bd2fc82506f36951ba612db3cf44fbe4da9158", "686efce04e1288d98f54ed6d21a4d78396a3d55b6a9517bdded39d3602d33dc3", "net.minecraft:launchwrapper:1.11", "org.ow2.asm:asm-all:5.0.3"),
            new Info("1.8.9", "1.8.9-SNAPSHOT", "1.8.9-SNAPSHOT-r08134E7-b8-2016-04-14_16-33-58", "/1.8.9-SNAPSHOT/liteloader-1.8.9-SNAPSHOT.jar", 1280555, "ba18ae3974825642845ef4891e72fe96644f5db0", "63a5ee3e0bb633176458bcc7ba014df9f72ea185c86a23dfb81723ad29cc4b03", "net.minecraft:launchwrapper:1.11", "org.ow2.asm:asm-all:5.0.3"),
            new Info("1.9", "1.9-SNAPSHOT", "1.9-SNAPSHOT-r089CAB5-b23-23", "/1.9-SNAPSHOT/liteloader-1.9-SNAPSHOT.jar", 1380321, "750390ec4e4bdd29be825918f5c8771f69f40755", "a685eb2bacddbd84536c48e59df2dec2780510f4e77db835fa8b0ed2de65a605", "net.minecraft:launchwrapper:1.11", "org.ow2.asm:asm-all:5.0.3"),
            new Info("1.9.4", "1.9.4", "1.9.4", "/1.9.4/liteloader-1.9.4.jar", 1404060, "00579b466fd7533fba0399cfb1731bd4f41e31cc", "0107a237fd59f71f75141def6536971b61eac76110f2943d4e6311e85ea19f4d", "net.minecraft:launchwrapper:1.12", "org.ow2.asm:asm-all:5.0.3"),
            new Info("1.10", "1.10-SNAPSHOT", "1.10-SNAPSHOT-rB840010-b4-4", "/1.10-SNAPSHOT/liteloader-1.10-SNAPSHOT.jar", 1397049, "8d91cbf433f08dc20bd54ac61bfeb523eb5522ba", "37fd1433112abf554ea11a3dcb835efded7d9d2b8ef0932a3d3341065ce19ba1", "net.minecraft:launchwrapper:1.12", "org.ow2.asm:asm-all:5.0.3"),
            new Info("1.10.2", "1.10.2", "1.10.2", "/1.10.2/liteloader-1.10.2.jar", 1477661, "f88852339ad79b7d66cc7f3d5caaebfac7356dfe", "06f81c56c5546de10b6c302173d533c56fac183729d21f46605e872d9a2e0623", "net.minecraft:launchwrapper:1.12", "org.ow2.asm:asm-all:5.0.3"),
            new Info("1.11", "1.11-SNAPSHOT", "1.11-SNAPSHOT-rC121D7D-b13-13", "/1.11-SNAPSHOT/liteloader-1.11-SNAPSHOT.jar", 1577336, "8e89317041dd55feba1dadbd3e84f3940113fc68", "07550fd53387aa79e7862574c34042024f94fe0a7a5f42b55ef956d15bbe1943", "net.minecraft:launchwrapper:1.12", "org.ow2.asm:asm-all:5.0.3"),
            new Info("1.11.2", "1.11.2-SNAPSHOT", "1.11.2-SNAPSHOT-r09AB166-b13-13", "/1.11.2-SNAPSHOT/liteloader-1.11.2-SNAPSHOT.jar", 1685422, "c76c4c716c8f727267f68f2dc4361fb580aaf9e6", "f063b4c03bb01993bfbc5bda2e74a15e9a22a98933a61e9c823e2cc1f07f2a60", "net.minecraft:launchwrapper:1.12", "org.ow2.asm:asm-all:5.0.3"),
            new Info("1.12", "1.12-SNAPSHOT", "1.12-SNAPSHOT-r4CA9C4E-b9-9", "/1.12-SNAPSHOT/liteloader-1.12-SNAPSHOT.jar", 1687699, "58453a5f375b0e3efe19125e73014145673eca80", "24fe09c49bb823a1685b4bc5f35f63c7a8c15e51e863dea5a3700f3cad3f08ad", "net.minecraft:launchwrapper:1.12", "org.ow2.asm:asm-all:5.0.3"),
            new Info("1.12.1", "1.12.1-SNAPSHOT", "1.12.1-SNAPSHOT-r98DC04C-b3-3", "/1.12.1-SNAPSHOT/liteloader-1.12.1-SNAPSHOT.jar", 1687807, "e4a4ca371083391192d5a2dc6b97d0a2996e083c", "cf2b8f1cf7d20f5774b39bcaf96efe8448aac5aaed07b5230d449042b3c36a13", "net.minecraft:launchwrapper:1.12", "org.ow2.asm:asm-all:5.0.3"),
            new Info("1.12.2", "1.12.2-SNAPSHOT", "1.12.2-SNAPSHOT-r4CC2BB0-b4-4", "/1.12.2-SNAPSHOT/liteloader-1.12.2-SNAPSHOT.jar", 1680383, "d71bcab251d1b36e4827c8f7e7499596a1bd7c62", "d7d6dbfb704e5e4393d4337c4af0ba21f680a6d42b36ddae4a2c7db59885d30e", "net.minecraft:launchwrapper:1.12", "org.ow2.asm:asm-all:5.2"),
        };
    }
}
